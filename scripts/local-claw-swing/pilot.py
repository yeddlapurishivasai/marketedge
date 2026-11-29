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

BASE = "https://market-edge-dr-api-01.azurewebsites.net"
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
ROOT = Path("/zeroclaw-data/.zeroclaw")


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
        assert sorted(t["name"] for t in send("tools/list", {}, 2)["tools"]) == sorted(expected)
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
        tools = [planner + "__paper_get_context", planner + "__paper_submit_plan"]
        is_bound = swing in names
        local = [planner, swing] if is_bound else [planner]
        expected_names.update(local)
        assert r["level"] == "supervised" and r["auto_approve"] == tools
        assert r["allowed_tools"] == tools + ([swing + "__paper_run_swing"] if is_bound else [])
        assert c["mcp_bundles"][planner]["servers"] == local
        s = servers[names.index(planner)]
        assert s["transport"] == "stdio" and s["args"] == ["paper-mcp"]
        assert s["command"] == str(ROOT / "shared/marketedge-swing-shadow")
        e = s["env"]
        assert set(e) == {"MARKETEDGE_PAPER_" + k for k in ("API_BASE", "API_APP_ID", "PORTFOLIO_ID", "TENANT_ID", "PLAN_AUTH", "PLAN_CLIENT_ID", "PLAN_CLIENT_SECRET")}
        assert e["MARKETEDGE_PAPER_API_BASE"].rstrip("/") == BASE and e["MARKETEDGE_PAPER_PORTFOLIO_ID"] == portfolio
        result[m] = {k: str(UUID(e["MARKETEDGE_PAPER_" + name])) for k, name in (("tenant", "TENANT_ID"), ("api", "API_APP_ID"), ("planner", "PLAN_CLIENT_ID"))}
        result[m]["bound"] = is_bound
        if is_bound:
            s2 = servers[names.index(swing)]
            assert s2["transport"] == "stdio" and s2["command"] == "/marketedge-swing/python"
            assert s2["args"] == ["-IB", "/marketedge-swing/swing-child.py", m]
            assert set(s2["env"]) == {"MARKETEDGE_SWING_ENVELOPE"}
        if verify:
            verify_tools(s, ["paper_get_context", "paper_submit_plan"])
            if is_bound:
                verify_tools(s2, ["paper_run_swing"])
    assert set(names) == expected_names
    return result


def amend(text, envelopes, discover=True):
    original = tomllib.loads(text)
    state = check(original)
    expected = copy.deepcopy(original)
    if not envelopes or set(envelopes) - PORTFOLIOS.keys():
        raise ValueError()
    for m, envelope in envelopes.items():
        if state[m]["bound"] or not re.fullmatch(r"[A-Za-z0-9+/]{300,31998}={0,2}", envelope):
            raise ValueError()
        p, s = f"marketedge_{m}_paper", f"marketedge_{m}_swing"
        child = {"name": s, "transport": "stdio", "command": "/marketedge-swing/python",
                 "args": ["-IB", "/marketedge-swing/swing-child.py", m], "tool_timeout_secs": 120,
                 "env": {"MARKETEDGE_SWING_ENVELOPE": envelope}}
        if discover:
            verify_tools(child, ["paper_run_swing"])
        expected["mcp"]["servers"].append(child)
        # Native v0.9 config patch does not expose the MCP server array. Accept only the
        # pilot's known single-line syntax; compare the entire parsed document before write.
        for section, key, item in (("mcp_bundles", "servers", s), ("risk_profiles", "allowed_tools", s + "__paper_run_swing")):
            old = expected[section][p][key]
            pattern = rf"(?m)(^\[{section}\.{p}\]\r?\n(?:[^\[\n][^\n]*\n)*?^{key} = ){re.escape(json.dumps(old))}(?=\r?$)"
            new = [*old, item]
            text, count = re.subn(pattern, lambda a: a[1] + json.dumps(new), text)
            if count != 1:
                raise ValueError()
            expected[section][p][key] = new
        text += "\n[[mcp.servers]]\n" + "\n".join(f"{key} = {json.dumps(value)}" for key, value in child.items() if key != "env")
        text += "\n[mcp.servers.env]\nMARKETEDGE_SWING_ENVELOPE = " + json.dumps(envelope) + "\n"
    actual = tomllib.loads(text)
    assert actual == expected
    check(actual)
    return text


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
        raw = path.read_bytes()
        if sys.argv[1:] == ["apply"]:
            apply(path, raw)
        else:
            print(json.dumps(check(tomllib.loads(raw.decode()), verify=sys.argv[1:] == ["verify"])))
    except Exception:
        sys.exit("Unexpected portfolio, tool, process, or agent configuration; refusing to bind.")
