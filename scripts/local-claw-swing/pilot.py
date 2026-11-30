"""Strict, read-only allowlist preflight or tools/list verification. Never calls a tool."""
import copy
import json
import os
from pathlib import Path
import re
import select
import stat
import subprocess
import sys
import tomllib

from uuid import UUID, uuid4

if not __debug__:
    raise RuntimeError("Pilot verification requires assertions enabled.")

BASE = "https://market-edge-dr-api-01.azurewebsites.net"
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
ROOT = Path("/zeroclaw-data/.zeroclaw")
PREVIEW = "paper_force_watchlist_preview"
PAIRED_WRITES = ("paper_prepare_watchlist", "paper_approve_and_add")
PROFILE = "custom.marketedge_foundry"
MODEL = "gpt-6-sol"
ENDPOINT = "https://yeddlapurishivasai-6995-resource.services.ai.azure.com/openai/v1/responses"
TIMEOUT = 420  # Pinned ZeroClaw caps this at 600; allow two 120s model passes plus API work.
PROFILE_KEYS = {"level", "allowed_tools", "auto_approve", "always_ask", "excluded_tools",
                "approval_route", "require_approval_for_medium_risk", "block_high_risk_commands", "deny_all_tools"}


def preview_env(c, market):
    profile = c["providers"]["models"]["custom"]["marketedge_foundry"]
    assert c["schema_version"] == 4 and c.get("secrets", {}).get("encrypt", True) is True
    assert c["agents"][market + "_swing"]["model_provider"] == PROFILE
    assert (profile["uri"], profile["model"], profile["wire_api"]) == (ENDPOINT, MODEL, "responses")
    key = profile["api_key"]
    assert re.fullmatch(r"enc2:(?:[0-9a-fA-F]{2}){29,4096}", key)
    return {"MARKETEDGE_PAPER_CHAT_PREVIEW": "1", "MARKETEDGE_PAPER_MARKET": market,
            "MARKETEDGE_FOUNDRY_MODEL": MODEL, "MARKETEDGE_FOUNDRY_ENDPOINT": ENDPOINT,
            "MARKETEDGE_FOUNDRY_API_KEY": key}


def verify_tools(s, expected):
    p = subprocess.Popen([s["command"], *s["args"]], env=s.get("env", {}), stdin=subprocess.PIPE,
                         stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, bufsize=1)
    def send(method, params=None, seq=None):
        req = {"jsonrpc": "2.0", "method": method}
        if seq is not None:
            req["id"] = seq
        if params is not None:
            req["params"] = params
        p.stdin.write(json.dumps(req) + "\n")
        p.stdin.flush()
        if seq is not None:
            assert select.select([p.stdout], [], [], 6)[0]
            resp = json.loads(p.stdout.readline())
            assert resp.get("id") == seq and "result" in resp
            return resp["result"]
    try:
        send("initialize", {"protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": {"name": "local-list-only", "version": "1"}}, 1)
        send("notifications/initialized")
        listed = send("tools/list", {}, 2)
        assert listed.get("nextCursor") is None
        assert sorted(t["name"] for t in listed["tools"]) == sorted(expected)
    finally:
        p.kill()
        p.wait(timeout=3)


def check(c, verify=False):
    servers = c["mcp"]["servers"]
    names = [s["name"] for s in servers]
    agents = c["agents"]
    assert set(agents) == {"default", "india_swing", "us_swing"} and not agents["default"].get("mcp_bundles")
    assert len(set(names)) == len(names)
    assert not c.get("scheduler", {}).get("enabled", False)
    expected_names, result = set(), {}
    for m, portfolio in PORTFOLIOS.items():
        planner, swing = f"marketedge_{m}_paper", f"marketedge_{m}_swing"
        a = agents[m + "_swing"]
        assert a["risk_profile"] == planner and a["skill_bundles"] == [f"marketedge_{m}"] and a["mcp_bundles"] == [planner]
        r = c["risk_profiles"][planner]
        tools = [planner + "__paper_get_context"]
        # Accept the previous exact policy for inspection/cutover. This is not a
        # discovery fallback: an actual child offering submission must fail verification.
        old_tools = tools + [planner + "__paper_submit_plan"]
        is_bound = swing in names
        local = [planner, swing] if is_bound else [planner]
        expected_names.update(local)
        assert r["level"] == "supervised"
        assert c["mcp_bundles"][planner]["servers"] == local
        s = servers[names.index(planner)]
        paired = s["args"] == ["paper-paired-mcp"]
        assert s["transport"] == "stdio" and (paired or s["args"] == ["paper-mcp"])
        assert s["command"] == str(ROOT / "shared/marketedge-swing-shadow")
        e = s["env"]
        opted = paired or "MARKETEDGE_PAPER_CHAT_PREVIEW" in e
        extra = preview_env(c, m) if opted else {}
        if paired:
            assert not is_bound and c.get("scheduler", {}).get("enabled") is False
            assert not c.get("channels") and not c.get("gateway", {}).get("allow_remote_admin", False)
            assert all(not x.get("delegates") and not x.get("channels") and not x.get("cron_jobs")
                       and not x.get("a2a", {}).get("published") and not x.get("acp_enable_mcp") for x in agents.values())
            extra.pop("MARKETEDGE_PAPER_CHAT_PREVIEW")
            extra["MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST"] = "1"
        assert set(e) == {"MARKETEDGE_PAPER_" + k for k in ("API_BASE", "API_APP_ID", "PORTFOLIO_ID", "TENANT_ID", "PLAN_AUTH", "PLAN_CLIENT_ID", "PLAN_CLIENT_SECRET")} | extra.keys()
        tool = planner + "__" + PREVIEW
        ask = r.get("always_ask", [])
        assert isinstance(ask, list) and all(isinstance(t, str) and t for t in ask)
        suffix = [swing + "__paper_run_swing"] if is_bound else []
        writes = [planner + "__" + name for name in PAIRED_WRITES] if paired else []
        assert r["allowed_tools"] in ([tools + [tool] + writes + suffix] if opted else [tools + suffix, old_tools + suffix])
        assert isinstance(r["auto_approve"], list) and set(r["auto_approve"]) <= set(tools if opted else old_tools)
        assert set(r["auto_approve"]) <= set(r["allowed_tools"])
        if opted:
            assert ask.count(tool) == 1 and tool not in r["auto_approve"]
            assert all(ask.count(t) == 1 and t not in r["auto_approve"] for t in writes)
            assert r.keys() <= PROFILE_KEYS and not r.get("deny_all_tools", False)
            assert r.get("approval_route", {}).get("on_no_approver", "deny") == "deny"
            assert all(e[k] == value for k, value in extra.items()) and s["tool_timeout_secs"] == TIMEOUT
            assert s.keys() == {"name", "command", "args", "transport", "env", "tool_timeout_secs"}
            assert e["MARKETEDGE_PAPER_PLAN_AUTH"] == "client-secret" and e["MARKETEDGE_PAPER_PLAN_CLIENT_SECRET"].startswith("enc2:")
        assert e["MARKETEDGE_PAPER_API_BASE"].rstrip("/") == BASE and e["MARKETEDGE_PAPER_PORTFOLIO_ID"] == portfolio
        result[m] = {k: str(UUID(e["MARKETEDGE_PAPER_" + name])) for k, name in (("tenant", "TENANT_ID"), ("api", "API_APP_ID"), ("planner", "PLAN_CLIENT_ID"))}
        result[m]["bound"] = is_bound
        result[m]["chat_preview"] = opted
        result[m]["paired_watchlist"] = paired
        if is_bound:
            s2 = servers[names.index(swing)]
            assert s2["transport"] == "stdio" and s2["command"] == "/marketedge-swing/python"
            assert s2["args"] == ["-IB", "/marketedge-swing/swing-child.py", m]
            assert set(s2["env"]) == {"MARKETEDGE_SWING_ENVELOPE"}
        if verify:
            # Catalog checks are intentionally offline. Only native ZeroClaw can unwrap
            # the real envelopes. Never give raw config values to a test subprocess.
            env = dict(e, MARKETEDGE_PAPER_API_BASE="http://127.0.0.1:1",
                       MARKETEDGE_PAPER_PLAN_AUTH="managed-identity")
            for key in ("MARKETEDGE_PAPER_PLAN_CLIENT_SECRET", "MARKETEDGE_PAPER_PLAN_CLIENT_ID"):
                env.pop(key)
            if opted:
                env["MARKETEDGE_FOUNDRY_API_KEY"] = "offline-discovery-only"
            verify_tools(dict(s, env=env), ["paper_get_context"] + ([PREVIEW] if opted else []) + (list(PAIRED_WRITES) if paired else []))
            if is_bound:
                verify_tools(s2, ["paper_run_swing"])
    assert set(names) == expected_names
    return result


def replace_list(text, expected, section, name, key, new):
    # Native v0.9 config patch does not expose the MCP server array. Accept only
    # the pilot's known single-line syntax and compare the entire document before write.
    old = expected[section][name][key]
    pattern = rf"(?m)(^\[{section}\.{name}\]\r?\n(?:[^\[\n][^\n]*\n)*?^{key} = ){re.escape(json.dumps(old))}(?=\r?$)"
    text, count = re.subn(pattern, lambda a: a[1] + json.dumps(new), text)
    if count != 1:
        raise ValueError()
    expected[section][name][key] = new
    return text


def amend(text, envelopes):
    original = tomllib.loads(text)
    if not envelopes or set(envelopes) - PORTFOLIOS.keys():
        raise ValueError()
    state = check(original, verify=True)
    if any(v["paired_watchlist"] for v in state.values()):
        raise ValueError("A paired-owner watchlist child cannot be combined with executor tools.")
    expected = copy.deepcopy(original)
    for m in PORTFOLIOS:
        p = f"marketedge_{m}_paper"
        retired = p + "__paper_submit_plan"
        for key in ("auto_approve", "allowed_tools"):
            old = expected["risk_profiles"][p][key]
            if retired in old:
                text = replace_list(text, expected, "risk_profiles", p, key, [t for t in old if t != retired])
    for m, envelope in envelopes.items():
        if state[m]["bound"] or not re.fullmatch(r"[A-Za-z0-9+/]{300,31998}={0,2}", envelope):
            raise ValueError()
        p, s = f"marketedge_{m}_paper", f"marketedge_{m}_swing"
        child = {"name": s, "transport": "stdio", "command": "/marketedge-swing/python",
                 "args": ["-IB", "/marketedge-swing/swing-child.py", m], "tool_timeout_secs": 120,
                 "env": {"MARKETEDGE_SWING_ENVELOPE": envelope}}
        verify_tools(child, ["paper_run_swing"])
        expected["mcp"]["servers"].append(child)
        for section, key, item in (("mcp_bundles", "servers", s), ("risk_profiles", "allowed_tools", s + "__paper_run_swing")):
            text = replace_list(text, expected, section, p, key, [*expected[section][p][key], item])
        text += "\n[[mcp.servers]]\n" + "\n".join(f"{key} = {json.dumps(value)}" for key, value in child.items() if key != "env")
        text += "\n[mcp.servers.env]\nMARKETEDGE_SWING_ENVELOPE = " + json.dumps(envelope) + "\n"
    actual = tomllib.loads(text)
    assert actual == expected
    check(actual)
    return text


def preview_amend(text):
    c = tomllib.loads(text)
    state = check(c)
    assert not any(v["bound"] or v["chat_preview"] for v in state.values())
    assert c.get("scheduler", {}).get("enabled", False) is False
    for market in PORTFOLIOS:
        p = f"marketedge_{market}_paper"
        r = c["risk_profiles"][p]
        tool = p + "__" + PREVIEW
        assert r.keys() <= PROFILE_KEYS and not r.get("deny_all_tools", False)
        assert r.get("approval_route", {}).get("on_no_approver", "deny") == "deny"
        for key in ("allowed_tools", "auto_approve"):
            new = [t for t in r[key] if t != p + "__paper_submit_plan"]
            if key == "allowed_tools":
                new.append(tool)
            if new != r[key]:
                text = replace_list(text, c, "risk_profiles", p, key, new)
        header = f"[risk_profiles.{p}]\n"
        assert text.count(header) == 1
        if "always_ask" not in r:
            text = text.replace(header, header + "always_ask = " + json.dumps([tool]) + "\n")
            r["always_ask"] = [tool]
        elif tool not in r["always_ask"]:
            # Insert into this table only, retaining the existing list, comments and ordering.
            start = text.index(header) + len(header)
            end = re.search(r"(?m)^\s*\[(?:\[|[A-Za-z_])", text[start:])
            stop = start + end.start() if end else len(text)
            block, n = re.subn(r"(?m)^([ \t]*always_ask[ \t]*=[ \t]*\[)", lambda a: a[1] + json.dumps(tool) + ", ",
                               text[start:stop])
            assert n == 1
            text = text[:start] + block + text[stop:]
            r["always_ask"] = [tool, *r["always_ask"]]
        s = next(x for x in c["mcp"]["servers"] if x["name"] == p)
        assert s["tool_timeout_secs"] == 30
        extra = preview_env(c, market)
        parts = re.split(r"(?m)(?=^\[\[mcp\.servers\]\]\n)", text)
        matches = [i for i, part in enumerate(parts) if re.search(rf'(?m)^name = "{p}"$', part)]
        assert len(matches) == 1
        i = matches[0]
        assert parts[i].startswith("[[mcp.servers]]\n") and parts[i].count("[mcp.servers.env]\n") == 1
        parts[i], n = re.subn(r"(?m)^tool_timeout_secs = 30(?=\n)", f"tool_timeout_secs = {TIMEOUT}", parts[i], count=1)
        assert n == 1
        parts[i] = parts[i].replace("[mcp.servers.env]\n", "[mcp.servers.env]\n" +
                                     "".join(f"{k} = {json.dumps(v)}\n" for k,v in extra.items()), 1)
        text = "".join(parts)
        s["env"].update(extra)
        s["tool_timeout_secs"] = TIMEOUT
    assert tomllib.loads(text) == c
    assert all(v["chat_preview"] for v in check(c).values())
    return text


def protected_bytes(path):
    a = path.lstat()
    assert path.resolve(strict=True) == path and stat.S_ISREG(a.st_mode) and a.st_nlink == 1
    assert a.st_uid == os.getuid() and stat.S_IMODE(a.st_mode) == 0o600 and a.st_size <= 4 * 1024 * 1024
    return path.read_bytes()


def exclusive_write(path, data):
    with os.fdopen(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb") as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())


def paired_amend(text):
    c = tomllib.loads(text)
    assert all(v["chat_preview"] and not v["paired_watchlist"] and not v["bound"] for v in check(c).values())
    if "enabled" not in c.get("scheduler", {}):
        assert "scheduler" not in c
        c["scheduler"] = {"enabled": False}
        text += "\n[scheduler]\nenabled = false\n"
    for market in PORTFOLIOS:
        p = f"marketedge_{market}_paper"
        r = c["risk_profiles"][p]
        writes = [p + "__" + name for name in PAIRED_WRITES]
        assert not any(t in r.get("excluded_tools", []) for t in writes)
        for key in ("allowed_tools", "always_ask"):
            text = replace_list(text, c, "risk_profiles", p, key, r[key] + [t for t in writes if t not in r[key]])
        s = next(x for x in c["mcp"]["servers"] if x["name"] == p)
        s["args"] = ["paper-paired-mcp"]
        flag = s["env"].pop("MARKETEDGE_PAPER_CHAT_PREVIEW")
        assert flag == "1"
        s["env"]["MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST"] = flag
    for old,new in (('args = ["paper-mcp"]','args = ["paper-paired-mcp"]'),
                    ('MARKETEDGE_PAPER_CHAT_PREVIEW = "1"','MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST = "1"')):
        text,n = re.subn("(?m)^"+re.escape(old)+"(?=\r?$)",lambda _:new,text)
        assert n == len(PORTFOLIOS)
    assert tomllib.loads(text) == c and all(v["paired_watchlist"] for v in check(c).values())
    return text


def preview_config(path, mode):
    kind, op = mode.split("-", 1)
    assert kind in ("preview", "paired") and op in ("rollback", "preflight", "apply")
    amend_config = paired_amend if kind == "paired" else preview_amend
    raw = protected_bytes(path)
    backup = path.with_name(".marketedge-before-paired-watchlist.toml" if kind == "paired" else ".marketedge-before-chat-preview.toml")
    if op == "rollback":
        if not backup.exists():
            # A failed release may have stopped before config installation. Never
            # synthesize the old config: accept an already-valid predecessor only.
            amend_config(raw.decode())
            return
        prior = protected_bytes(backup)
        assert raw in (prior, amend_config(prior.decode()).encode())
        changed = prior
    else:
        changed = amend_config(raw.decode()).encode()
        if op == "preflight":
            assert not backup.exists() and not backup.is_symlink()
            return
        exclusive_write(backup, raw)  # Only on the same protected volume, never exported.
    staged = path.with_name(".preview-" + uuid4().hex)
    try:
        exclusive_write(staged, changed)
        assert protected_bytes(path) == raw
        os.replace(staged, path)
        assert protected_bytes(path) == changed
        if op == "rollback":
            backup.unlink()
    finally:
        staged.unlink(missing_ok=True)


def apply(path, raw):
    envelopes = json.load(sys.stdin)
    changed = amend(raw.decode(), envelopes).encode()
    meta = path.lstat()
    assert stat.S_ISREG(meta.st_mode) and meta.st_uid == os.getuid() and stat.S_IMODE(meta.st_mode) == 0o600
    staged = path.with_name(".bind-" + uuid4().hex)
    try:
        with os.fdopen(os.open(staged, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb") as file:
            file.write(changed)
            file.flush()
            os.fsync(file.fileno())
        assert path.read_bytes() == raw
        os.replace(staged, path)
    finally:
        staged.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        path = ROOT / "config.toml"
        if len(sys.argv) == 2 and sys.argv[1] in {f"{kind}-{op}" for kind in ("preview", "paired") for op in ("preflight", "apply", "rollback")}:
            preview_config(path, sys.argv[1])
        elif sys.argv[1:] == ["apply"]:
            apply(path, path.read_bytes())
        else:
            assert sys.argv[1:] in ([], ["verify"])
            print(json.dumps(check(tomllib.loads(path.read_text()), verify=sys.argv[1:] == ["verify"])))
    except Exception:
        sys.exit("Unexpected portfolio, tool, process, or agent configuration; refusing to bind.")
