import json
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer


TOOL = "shadow__swing_get_prompt"
VALIDATE = "shadow__swing_validate_reply"
MARKER = "VERIFIED_ZEROCLAW_STDIO_HANDOFF"
SQL_MARKER = "VERIFIED_ZEROCLAW_SQL_SELECTION "
PROMPT_CALL = "call_fixture_prompt"
VALIDATE_CALL = "call_fixture_validate"


def call_tool(name, call_id, arguments):
    return {
        "role": "assistant", "content": None,
        "tool_calls": [{"id": call_id, "type": "function",
                        "function": {"name": name, "arguments": json.dumps(arguments)}}],
    }, "tool_calls"


def complete(content):
    return {"role": "assistant", "content": content}, "stop"


def tool_value(message):
    value = message["content"]
    if isinstance(value, str) and value.startswith("{"):
        value = json.loads(value)
    if isinstance(value, dict) and "structuredContent" in value:
        return value["structuredContent"]
    if isinstance(value, dict) and "content" in value:
        value = value["content"]
    if isinstance(value, list):
        value = value[0]["text"]
    return value


def selection_from_prompt(prompt):
    header, rows = prompt.split("\nCANDIDATES (one JSON line per ticker)\n", 1)
    envelope = json.loads(header.split("\nCONTEXT\n", 1)[1])
    candidates = [json.loads(row) for row in rows.splitlines()]
    if (envelope["asOfSession"], envelope["targetSession"], envelope["market"]) != (
        "2024-01-04", "2024-01-05", "india"
    ) or [row["ticker"] for row in candidates] != ["PAPERBUY", "PAPERSKIP"]:
        raise ValueError("Expected the certified synthetic SQL fixture in the MCP prompt")
    weekly = [row["technical"]["stage2"] for row in candidates]
    if [(s["weekNumber"], s["quadrant"], s["adClassification"], s["adRatio"], s["classification"]) for s in weekly] != [
        ("2023-W52", "leading", "accumulating", 0.72, "continuing"),
        ("2023-W52", "improving", None, None, "reentry"),
    ]:
        raise ValueError("Weekly Stage 2 fields did not reach the model intact")
    selection = {name: envelope[name] for name in ("snapshotId", "portfolioId", "targetSession")}
    selection["watchlist"] = []
    for candidate in candidates:
        # Bound identities and evidence must come from the tool; model policy is deterministic.
        stop, = candidate["confirmedSwingLows"]
        if candidate["completedDailyBarCount"] != 60:
            raise ValueError("Missing complete SQL candle evidence in prompt")
        ma = candidate["movingAverages"]
        if (float(ma["ema10"]), float(ma["ema10ReferenceClose"]), float(ma["closeVsEma10Pct"]), ma["ema10AsOf"]) != (
            100, 100, 0, envelope["asOfSession"]
        ):
            raise ValueError("Completed EMA10 extension evidence did not reach the model")
        selection["watchlist"].append({
            "ticker": candidate["ticker"], "confidence": 81,
            "reason": "Selected by the offline model fixture.",
            "entryThesis": {
                "setup": "Synthetic base at 100.",
                "confirmation": "A completed close from 100 to 102.",
                "invalidation": "Break of the supplied confirmed low.",
                "priorityRationale": "Prefer the clearer technical pivot before the fundamental-only candidate.",
            },
            "trigger": 100, "maxEntry": 102, "stopEvidenceId": stop, "maxQuantity": 100,
        })
    return json.dumps(selection, separators=(",", ":"))


def tool_results(history):
    return [message for message in history if message.get("role") == "tool"]


def sql_response(history, tools):
    messages = tool_results(history)
    if not messages:
        if tools != {TOOL, VALIDATE}:
            raise ValueError("Expected exactly the two offline MCP tools")
        return call_tool(TOOL, PROMPT_CALL, {})
    if messages[0].get("tool_call_id") != PROMPT_CALL:
        raise ValueError("Missing the prompt call result")
    reply = selection_from_prompt(tool_value(messages[0]))
    if len(messages) == 1:
        return call_tool(VALIDATE, VALIDATE_CALL, {"reply": reply})
    if len(messages) != 2 or messages[1].get("tool_call_id") != VALIDATE_CALL:
        raise ValueError("Missing the validation call result")
    calls = [
        call["function"]
        for message in history if message.get("role") == "assistant"
        for call in message.get("tool_calls") or []
        if call["id"] == VALIDATE_CALL
    ]
    if len(calls) != 1 or calls[0]["name"] != VALIDATE:
        raise ValueError("Missing the validation call in model history")
    submitted = json.loads(calls[0]["arguments"])
    if submitted != {"reply": reply}:
        raise ValueError("ZeroClaw did not send the exact model reply for validation")
    validated = tool_value(messages[1])
    if isinstance(validated, str):
        validated = json.loads(validated)
    selection = json.loads(reply)
    binding = {name: selection[name] for name in ("snapshotId", "portfolioId", "targetSession")}
    if validated != {"valid": True, **binding}:
        raise ValueError("Rust MCP did not validate the SQL selection and its binding")
    return complete(SQL_MARKER + submitted["reply"])


def prompt_response(history, tools):
    messages = tool_results(history)
    if messages:
        content = json.dumps(messages)
        if "synthetic-india-2026-11-26" not in content or "EXAMPLE" not in content:
            raise ValueError("Missing real shadow MCP content")
        return complete(MARKER)
    if tools != {TOOL}:
        raise ValueError("Expected only the bound shadow prompt tool")
    return call_tool(TOOL, "call_fixture", {})


class Fixture(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        if not self.path.endswith("/chat/completions") or not 0 < length <= 2_000_000:
            self.send_error(400)
            return
        try:
            request = json.loads(self.rfile.read(length))
            tools = {item["function"]["name"] for item in request.get("tools", [])}
            message, finish = self.respond(request.get("messages", []), tools)
        except (ValueError, KeyError, TypeError, AttributeError) as error:
            self.send_error(422, str(error))
            return
        response = json.dumps({
            "id": "chatcmpl-fixture", "object": "chat.completion", "created": 0,
            "model": "local-contract-fixture",
            "choices": [{"index": 0, "message": message, "finish_reason": finish}],
            "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
        }).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)


if __name__ == "__main__":
    Fixture.respond = staticmethod(sql_response if sys.argv[1:] == ["sql"] else prompt_response)
    HTTPServer(("127.0.0.1", 18765), Fixture).serve_forever()
