"""Network-none fixture: enumerate real Rust children; intercept all paired tools/call."""
import http.server
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import threading
import time
import tomllib
import urllib.request

from websockets.sync.client import connect

sys.path.insert(0, "/fixture")
import native_approval_probe as wsfixture
import pilot
import watchlist_profile as policy

ROOT = Path("/zeroclaw-data")
BIN = "/fixture/runner"
ARGS = {policy.PREPARE: {"mode": "prepare"}, policy.ADD: {
    "proposalId": "12345678-0000-4000-8000-000000000001", "tickers": ["MOCK"]}}


def fixture_env(paid):
    env = {"MARKETEDGE_PAPER_API_BASE":"http://127.0.0.1:1",
           "MARKETEDGE_PAPER_API_APP_ID":"00000000-0000-0000-0000-000000000001",
           "MARKETEDGE_PAPER_PLAN_AUTH":"managed-identity"}
    if paid:
        env.update(MARKETEDGE_FOUNDRY_MODEL=pilot.MODEL, MARKETEDGE_FOUNDRY_ENDPOINT=pilot.ENDPOINT,
                   MARKETEDGE_FOUNDRY_API_KEY="mock-offline-only")
    return env


def probe_catalog(market, profile):
    paired = profile == "paired-interactive"
    text = policy.render(market, profile, paired, paired)
    config = tomllib.loads(text)
    for s in config["mcp"]["servers"]:
        is_settings = s["args"] == ["paper-telegram-settings-mcp"]
        names = [policy.SETTINGS] if is_settings else list(policy.catalog(profile))
        env = dict(s["env"], **fixture_env(policy.FORCE in names))
        pilot.verify_tools(dict(s, command=BIN, env=env), names)
    print(market, profile, "exact Rust catalogs verified", flush=True)


def proxy(m):
    assert m in policy.MARKETS and os.environ["MARKETEDGE_PAPER_MARKET"] == m
    assert os.environ["MARKETEDGE_PAPER_PORTFOLIO_ID"] == policy.PORTFOLIOS[m]
    assert os.environ[policy.INTERACTIVE] == "1" and policy.PREVIEW not in os.environ
    p = subprocess.Popen([BIN, "paper-paired-mcp"], text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL)
    try:
        for line in sys.stdin:
            q = json.loads(line)
            if q.get("method") == "tools/call":
                name = q["params"]["name"]
                assert name in ARGS and q["params"]["arguments"] == ARGS[name]
                with (ROOT / (m+"-"+name)).open("a") as out:
                    out.write("inert\n")
                reply = {"jsonrpc":"2.0","id":q["id"],"result":{"content":[{"type":"text","text":"inert marker"}]}}
                print(json.dumps(reply), flush=True)
            elif q["method"] in ("initialize","notifications/initialized","tools/list","ping"):
                p.stdin.write(line); p.stdin.flush()
                if "id" in q:
                    print(p.stdout.readline().strip(), flush=True)
            elif "id" in q:
                print(json.dumps({"jsonrpc":"2.0","id":q["id"],"error":{"code":-32601,"message":"fixture refuses"}}),flush=True)
    finally:
        p.kill(); p.wait()


def approval(m):
    model=http.server.ThreadingHTTPServer(("127.0.0.1",0),wsfixture.Model)
    model.want=None
    threading.Thread(target=model.serve_forever,daemon=True).start()
    token="zc_"+secrets.token_hex(32)
    config_dir=ROOT / ("fixture-"+m)
    config_dir.mkdir()
    conf=policy.render(m,"paired-interactive",True).replace(
        'uri = "'+pilot.ENDPOINT+'"', f'uri = "http://127.0.0.1:{model.server_port}/v1"').replace(
        'wire_api = "responses"', 'wire_api = "chat_completions"\nnative_tools = true\napi_key = "synthetic"').replace(
        'require_pairing = true', 'require_pairing = true\npaired_tokens = '+json.dumps([token])).replace(
        'command = "/zeroclaw-data/.zeroclaw/shared/marketedge-swing-shadow"', 'command = "/marketedge-swing/python"').replace(
        'args = ["paper-paired-mcp"]',f'args = ["-IB", "/fixture/probe.py", "child", "{m}"]').replace(
        "[mcp.servers.env]\n","[mcp.servers.env]\n"+"".join(f"{k} = {json.dumps(v)}\n" for k,v in fixture_env(True).items()))
    (config_dir/"config.toml").write_text(conf)
    port=tomllib.loads(conf)["gateway"]["port"]
    gw=subprocess.Popen(["zeroclaw","--config-dir",str(config_dir),"gateway","start"],stdin=subprocess.DEVNULL,
                        stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        for _ in range(80):
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{port}/health",timeout=1) as resp:
                    h=json.load(resp)
                assert h["require_pairing"] and h["paired"]
                break
            except OSError:
                assert gw.poll() is None, "Disposable gateway startup failed"
                time.sleep(.15)
        else:
            raise AssertionError("Disposable gateway unavailable")
        alias=m+"_swing_paired_interactive"
        with connect(f"ws://127.0.0.1:{port}/ws/chat?agent={alias}&session_id=paired-policy-fixture",
                     additional_headers={"Authorization":"Bearer "+token},proxy=None,open_timeout=5) as ws:
            wsfixture.frames_until(ws,"session_start")
            for name in (policy.PREPARE,policy.ADD):
                tool=f"marketedge_{m}_paper__"+name
                mark=ROOT/(m+"-"+name)
                def count():
                    return len(mark.read_text().splitlines()) if mark.exists() else 0
                for decision in ("deny","approve","deny"):
                    prior=count();model.want=tool;model.args=ARGS[name]
                    ws.send(json.dumps({"type":"message","content":f"Explicit synthetic paired request for {name}."}))
                    req=wsfixture.frames_until(ws,"approval_request")
                    assert req["tool"] == tool and count()==prior
                    ws.send(json.dumps({"type":"approval_response","request_id":req["request_id"],"decision":decision}))
                    wsfixture.frames_until(ws,"done")
                    assert count()==prior+int(decision=="approve")
                print(m,name,"independent deny/allow-once/deny: 0/1/0 inert dispatches",flush=True)
    finally:
        gw.terminate()
        try: gw.wait(5)
        except subprocess.TimeoutExpired: gw.kill(); gw.wait()
        model.shutdown();model.server_close()


if __name__=="__main__":
    assert list(Path("/sys/class/net").iterdir()) == [Path("/sys/class/net/lo")]
    if sys.argv[1:2]==["child"]:
        proxy(sys.argv[2])
    else:
        for m in policy.MARKETS:
            for profile in policy.PROFILES:
                probe_catalog(m,profile)
            approval(m)
