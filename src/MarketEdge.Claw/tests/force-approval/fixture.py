"""Loopback-only MCP + deterministic model for the pinned gateway approval contract."""
import json
import re
import secrets
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

SERVER = "marketedge_india_paper"
GET = "paper_get_context"
FORCE = "paper_force_watchlist_preview"
QUALIFIED = {n: f"{SERVER}__{n}" for n in (GET, FORCE)}
STATUS_PROMPT = "Show my India watchlist status. Do not force a preview."
FORCE_PROMPT = "Force the India watchlist preview now and show me the new list."
DISPATCH = Path("/tmp/fixture-dispatch.jsonl")
PROPOSAL = Path("/tmp/fixture-proposal.json")
TARGET = "2099-01-05"


def mcp():
    tools = [
        {"name": GET, "description": "Read the accepted watchlist.",
         "inputSchema": {"type": "object", "additionalProperties": False}, "annotations": {"readOnlyHint": True}},
        {"name": FORCE, "description": "Explicitly requested, budgeted, unpublished preview.",
         "inputSchema": {"type": "object", "properties": {"mode": {"const": "force"}},
                         "additionalProperties": False, "required": ["mode"]}, "annotations": {"readOnlyHint": False}},
    ]
    for line in sys.stdin:
        req = json.loads(line)
        if "id" not in req:
            continue
        method = req["method"]
        if method == "initialize":
            result = {"protocolVersion": req["params"]["protocolVersion"], "capabilities": {"tools": {}},
                      "serverInfo": {"name": "approval-fixture", "version": "1"}}
        elif method == "tools/list":
            result = {"tools": tools}
        elif method == "tools/call":
            name, args = req["params"]["name"], req["params"].get("arguments", {})
            with DISPATCH.open("a") as out:
                print(json.dumps({"name": name, "args": args}), file=out)
            if name == GET and args == {}:
                value = {"status": "prepared", "acceptedPlan": {"targetSession": TARGET, "tickers": ["CUPID"], "count": 1}}
            elif name == FORCE and args == {"mode": "force"}:
                value = {"status": "preview", "published": False, "targetSession": TARGET,
                         "rankedTickers": [], "reviewedTickers": [],
                         "proposedWatchlist": [{"ticker": "NEW" + secrets.token_hex(3).upper(),
                                                "trigger": 102, "maxEntry": 104, "reason": "Synthetic base"}]}
                symbol = value["proposedWatchlist"][0]["ticker"]
                value["rankedTickers"] = ["RANKONLY", symbol, "REVIEWED"]
                value["reviewedTickers"] = [symbol, "REVIEWED"]
                PROPOSAL.write_text(json.dumps(value))
            else:
                raise ValueError(f"Unexpected dispatch {name} {args}")
            result = {"structuredContent": value, "content": [{"type": "text", "text": json.dumps(value)}]}
        else:
            print(json.dumps({"jsonrpc": "2.0", "id": req["id"],
                              "error": {"code": -32601, "message": "Method not found"}}), flush=True)
            continue
        print(json.dumps({"jsonrpc": "2.0", "id": req["id"], "result": result}), flush=True)


def model_turn(req):
    history = req["messages"]
    instructions = "\n".join(str(m["content"]) for m in history if m["role"] == "system")
    if not req.get("tools") and instructions.startswith("You are a memory consolidation engine."):
        return {"role": "assistant", "content": '{"history_entry":"Fixture turn.","memory_update":null}'}, "stop"
    assert "Explicit force preview" in instructions and "Proposed watchlist (unpublished)" in instructions, \
        "Expected the shipped India force/status skill in the model prompt"
    last_user = max(i for i, m in enumerate(history) if m["role"] == "user")
    prompt = history[last_user]["content"]
    if FORCE_PROMPT in prompt:
        name, args = FORCE, {"mode": "force"}
    elif STATUS_PROMPT in prompt:
        name, args = GET, {}
    else:
        raise ValueError("Missing current user intent")
    results = [m for m in history[last_user + 1:] if m["role"] == "tool"]
    if not results:
        assert {t["function"]["name"] for t in req["tools"]} == set(QUALIFIED.values())
        assert QUALIFIED[name] in instructions
        return {"role": "assistant", "tool_calls": [{"id": "call_" + secrets.token_hex(4), "type": "function",
                "function": {"name": QUALIFIED[name], "arguments": json.dumps(args)}}]}, "tool_calls"
    assert len(results) == 1
    content = results[0]["content"]
    if name == FORCE and any(word in content.lower() for word in ("denied", "timed out", "timeout")):
        return {"role": "assistant", "content": "Preview denied; no proposed list."}, "stop"
    value = json.loads(content)
    if "structuredContent" in value:
        value = value["structuredContent"]
    if name == GET:
        assert value["status"] == "prepared"
        text = f"Accepted watchlist for {value['acceptedPlan']['targetSession']}: {', '.join(value['acceptedPlan']['tickers'])}."
    else:
        assert value["status"] == "preview" and value["published"] is False
        pick, = value["proposedWatchlist"]
        assert re.fullmatch(r"NEW[0-9A-F]{6}", pick["ticker"])
        text = (f"Proposed watchlist (unpublished) for {value['targetSession']}: {pick['ticker']}; "
                f"trigger {pick['trigger']}, ceiling {pick['maxEntry']}, {pick['reason']}.")
    return {"role": "assistant", "content": text}, "stop"


class Fixture(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers["Content-Length"])
        assert self.path == "/v1/chat/completions" and 0 < length < 2_000_000
        req = json.loads(self.rfile.read(length))
        try:
            msg, reason = model_turn(req)
        except (ValueError, KeyError, TypeError, AssertionError) as exc:
            print(f"Fixture rejected model request: {exc!r}; "
                  f"roles={[m['role'] for m in req['messages']]} tools={[t['function']['name'] for t in req.get('tools', [])]}",
                  file=sys.stderr, flush=True)
            self.send_error(422, "Unexpected model request")
            return
        envelope = {"id": "fixture", "model": req["model"], "created": 0}
        if req.get("stream"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            for idx, tool in enumerate(msg.get("tool_calls", [])):
                tool["index"] = idx
            for delta, finish in ((msg, None), ({}, reason)):
                chunk = {**envelope, "object": "chat.completion.chunk",
                         "choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
                self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
            self.wfile.write(b"data: [DONE]\n\n")
        else:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            body = {**envelope, "object": "chat.completion",
                    "choices": [{"index": 0, "message": msg, "finish_reason": reason}]}
            self.wfile.write(json.dumps(body).encode())


if __name__ == "__main__":
    if sys.argv[1:] == ["mcp"]:
        mcp()
    elif sys.argv[1:] == ["model"]:
        ThreadingHTTPServer(("127.0.0.1", 18765), Fixture).serve_forever()
    else:
        raise SystemExit("fixture.py mcp | model")
