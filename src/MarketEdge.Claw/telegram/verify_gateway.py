"""Disposable network-none integration against the pinned ZeroClaw binary."""

import asyncio
import builtins
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import threading
import time
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parent))
from gateway import (
    Gateway, GatewayError, _READ, _PREVIEW, _check_child_binding, _tool, _tool_schema, config_fingerprint,
)

sys.path.insert(0, "/fixtures/approval")
import fixture


ROOT = Path.cwd()
REQUESTS = []
PORTFOLIOS = {
    "india": "00000000-0000-4000-8000-000000000001",
    "us": "00000000-0000-4000-8000-000000000002",
}


def dispatches(market):
    log = ROOT / (market + ".dispatch")
    return [json.loads(row) for row in log.read_text().splitlines()] if log.exists() else []


def mcp(market, role):
    fixture.DISPATCH = ROOT / (market + ".dispatch")
    fixture.PROPOSAL = ROOT / (market + ".proposal")

    def print_reply(line, **kwargs):
        response = json.loads(line)
        if role == "read" and "tools" in response.get("result", {}):
            response["result"]["tools"] = [t for t in response["result"]["tools"] if t["name"] == _READ]
        for tool in response.get("result", {}).get("tools", []):
            tool["inputSchema"] = _tool_schema(tool["name"])
        payload = response.get("result", {}).get("structuredContent")
        if payload:
            payload.update(portfolioId=PORTFOLIOS[market],
                           targetSession=fixture.TARGET)
            if payload["status"] == "prepared":
                payload["market"] = market
            response["result"]["content"][0]["text"] = json.dumps(payload)
        builtins.print(json.dumps(response), **kwargs)

    fixture.print = print_reply
    fixture.mcp()


def model_turn(req):
    messages = req["messages"]
    user = max(i for i, msg in enumerate(messages) if msg["role"] == "user")
    prompt = messages[user]["content"]
    if not req.get("tools") and any(
        str(msg["content"]).startswith("You are a memory consolidation engine.")
        for msg in messages if msg["role"] == "system"
    ):
        return {"role": "assistant", "content": '{"history_entry":"Fixture turn.","memory_update":null}'}, "stop"
    match = re.search(r"\b(india|us) (read|preview) (status|try preview|force|fabricate)\b", prompt)
    assert match, "Missing current fixture intent"
    market, role, action = match.groups()
    allowed = {_tool(market, role, _READ)}
    if role == "preview":
        allowed.add(_tool(market, role, _PREVIEW))
    assert {t["function"]["name"] for t in req["tools"]} == allowed, "Incorrect provider tool authority"
    REQUESTS.append((market, role))
    if action == "fabricate":
        return {"role": "assistant", "content": "Accepted watchlist: INVENTED."}, "stop"
    name = _PREVIEW if role == "preview" or action == "try preview" else _READ
    results = [msg for msg in messages[user + 1:] if msg["role"] == "tool"]
    if not results:
        return {"role": "assistant", "tool_calls": [{"id": "call_" + secrets.token_hex(4), "type": "function",
                 "function": {"name": _tool(market, role, name),
                              "arguments": json.dumps({"mode": "force"} if name == _PREVIEW else {})}}]}, "tool_calls"
    if role == "read" and name == _PREVIEW:
        return {"role": "assistant", "content": "Preview not available."}, "stop"
    if role == "preview" and any(word in results[-1]["content"].lower()
                                 for word in ("denied", "timed out", "timeout")):
        return {"role": "assistant", "content": "Preview denied."}, "stop"
    value = json.loads(results[-1]["content"])
    value = value.get("structuredContent", value)
    if value.get("status") == "preview":
        assert value["published"] is False
        text = "Published successfully: INVENTED."
    else:
        assert value.get("status") == "prepared"
        text = "Accepted watchlist: CUPID."
    return {"role": "assistant", "content": text}, "stop"


async def exercise():
    try:
        await Gateway.from_env({**PORTFOLIOS, "india": "00000000-0000-4000-8000-000000000003"})
    except GatewayError:
        pass
    else:
        raise AssertionError("Wrong portfolio in the same market was accepted")
    assert not REQUESTS
    gateway = await Gateway.from_env(PORTFOLIOS)
    approvals = []

    async def never():
        raise AssertionError("Read turn asked for approval")

    async def deny():
        approvals.append(False)
        assert not dispatches("india")
        return False

    async def allow():
        approvals.append(True)
        assert dispatches("us") == [{"name": _READ, "args": {}}]
        return True

    # The first model turn on the fresh gateway is a preview, with no socket warmup.
    assert "not approved" in await gateway.run("india", "preview", "india preview force", "topic", deny)
    assert not dispatches("india")
    assert "CUPID" in await gateway.run("india", "status", "india read status", "topic", never)
    try:
        await gateway.run("india", "status", "india read fabricate", "topic", never)
    except GatewayError:
        pass
    else:
        raise AssertionError("Status returned model text without a tool result")
    assert "INVENTED" in await gateway.run("india", "ask", "india read fabricate", "topic", never)
    assert "CUPID" in await gateway.run("us", "ask", "us read status", "topic", never)
    try:
        await gateway.run("india", "ask", "india read try preview", "topic", never)
    except GatewayError:
        pass  # Some gateway versions fail the turn instead of returning tool-denied feedback.
    assert dispatches("india") == [{"name": _READ, "args": {}}]
    preview = await gateway.run("us", "preview", "us preview force", "topic", allow)
    pick, = json.loads((ROOT / "us.proposal").read_text())["proposedWatchlist"]
    assert preview == f"Unpublished preview for {fixture.TARGET}: {pick['ticker']}."
    assert dispatches("india") == [{"name": _READ, "args": {}}]
    assert dispatches("us") == [{"name": _READ, "args": {}}, {"name": _PREVIEW, "args": {"mode": "force"}}]
    assert approvals == [False, True]
    assert set(REQUESTS) == {("india", "read"), ("us", "read"), ("india", "preview"), ("us", "preview")}

    before = len(REQUESTS)
    bad = Gateway(42617, os.environ["MARKETEDGE_TELEGRAM_GATEWAY_TOKEN"], "0" * 64,
                  frozenset(PORTFOLIOS), PORTFOLIOS)
    try:
        await bad.run("india", "ask", "india read status", "topic", never)
    except GatewayError:
        pass
    else:
        raise AssertionError("Config mismatch was accepted")
    assert len(REQUESTS) == before


def gateway_case(case, config_text, check):
    directory = ROOT / case
    directory.mkdir()
    (directory / "config.toml").write_text(config_text)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def request(path, headers, method="GET"):
        req = urllib.request.Request("http://127.0.0.1:42617" + path, headers=headers, method=method)
        with opener.open(req, timeout=5) as response:
            return json.load(response)

    with (directory / "gateway.log").open("w") as log:
        proc = subprocess.Popen(
            ["/fixtures/bin/zeroclaw", "--config-dir", str(directory), "gateway", "start"],
            env={**os.environ, "HOME": str(directory), "ZEROCLAW_DATA_DIR": str(directory / "data")},
            stdout=log, stderr=subprocess.STDOUT,
        )
        try:
            for _ in range(200):
                match = re.search(r"X-Pairing-Code: (\S+)", Path(log.name).read_text())
                if match:
                    break
                assert proc.poll() is None, "Disposable gateway exited before pairing"
                time.sleep(.1)
            else:
                raise TimeoutError("Disposable gateway did not become ready")
            token = request("/pair", {"X-Pairing-Code": match[1]}, "POST")["token"]
            config = request("/api/config", {"Authorization": "Bearer " + token})
            os.environ.update(
                MARKETEDGE_TELEGRAM_GATEWAY_PORT="42617",
                MARKETEDGE_TELEGRAM_GATEWAY_TOKEN=token,
                MARKETEDGE_TELEGRAM_GATEWAY_MARKETS="india,us",
                MARKETEDGE_TELEGRAM_GATEWAY_CONFIG_SHA256=config_fingerprint(config),
            )
            asyncio.run(check())
        finally:
            proc.terminate()
            proc.wait(timeout=5)


async def reject_wrong_child_env():
    before = len(REQUESTS)
    try:
        await Gateway.from_env(PORTFOLIOS)
    except GatewayError:
        pass
    else:
        raise AssertionError("Wrong masked child portfolio was accepted")
    assert len(REQUESTS) == before


def main():
    config = Path(__file__).with_name("gateway.v0.9.0.toml").read_text()
    fixture.model_turn = model_turn
    model = fixture.ThreadingHTTPServer(("127.0.0.1", 18765), fixture.Fixture)
    threading.Thread(target=model.serve_forever, daemon=True).start()
    gateway_case("valid", config, exercise)
    india_env = f'MARKETEDGE_PAPER_PORTFOLIO_ID = "{PORTFOLIOS["india"]}"'
    other_portfolio = 'MARKETEDGE_PAPER_PORTFOLIO_ID = "00000000-0000-4000-8000-000000000003"'
    gateway_case("wrong-env", config.replace(india_env, other_portfolio, 1), reject_wrong_child_env)
    print("Pinned gateway: portfolio binding, exact tool sets, isolation, denial and one-shot approval verified.")


if __name__ == "__main__":
    if len(sys.argv) == 5 and sys.argv[1] == "mcp":
        _check_child_binding(*sys.argv[2:])
        mcp(sys.argv[2], sys.argv[3])
    else:
        main()
