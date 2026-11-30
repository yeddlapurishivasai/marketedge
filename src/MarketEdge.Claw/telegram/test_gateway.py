import json
import os
import unittest
from unittest.mock import AsyncMock, patch

import gateway


TOKEN = "fixture-token-is-not-a-secret"
PORTFOLIOS = {"india": "00000000-0000-4000-8000-000000000001",
              "us": "00000000-0000-4000-8000-000000000002"}


class Wire:
    subprotocol = "zeroclaw.v1"

    def __init__(self, *events):
        self.events = iter(events)
        self.sent = []

    async def send(self, message):
        self.sent.append(json.loads(message))

    async def recv(self):
        return json.dumps(next(self.events))

    async def __aenter__(self):
        return self

    async def __aexit__(self, *args):
        return False


def approval_request(market="india", request_id="request-1", ttl=120):
    return {"type": "approval_request", "tool": gateway._tool(market, "preview", gateway._PREVIEW),
            "request_id": request_id, "timeout_secs": ttl, "arguments_summary": "mode: force"}


def evidence_frames(intent, **overrides):
    preview = intent == "preview"
    name = gateway._tool("india", "preview" if preview else "read",
                         gateway._PREVIEW if preview else gateway._READ)
    target = "2099-01-05"
    data = {"targetSession": target, "portfolioId": PORTFOLIOS["india"]}
    if preview:
        data.update(status="preview", published=False, proposedWatchlist=[{"ticker": "NEW"}])
    else:
        data.update(market="india", status="prepared",
                    acceptedPlan={"targetSession": target, "tickers": ["CUPID"], "count": 1})
    data.update(overrides)
    return ({"type": "tool_call", "name": name, "id": "call", "args": {"mode": "force"} if preview else {}},
            {"type": "tool_result", "name": name, "id": "call", "output": json.dumps(data)})


class GatewayTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.gw = gateway.Gateway(42617, TOKEN, "0" * 64, frozenset(PORTFOLIOS), PORTFOLIOS)

    async def test_unattested_gateway_never_opens_chat(self):
        callback = AsyncMock(return_value=True)
        with patch.object(self.gw, "_verify", side_effect=gateway.GatewayError("config mismatch")), \
                patch.object(gateway, "_NoRedirect") as connect:
            with self.assertRaises(gateway.GatewayError):
                await self.gw.run("india", "preview", "prompt", "topic", callback)
            connect.assert_not_called()
        callback.assert_not_awaited()

    async def test_scope_and_no_redirects_or_ambient_proxies(self):
        callback = AsyncMock()
        with patch.object(self.gw, "_verify", new_callable=AsyncMock) as attest, \
                patch.object(gateway, "_NoRedirect", side_effect=lambda *a, **k: Wire(
                    {"type": "done", "content": "Answer"})) as connect:
            for market in ("india", "india", "us"):
                self.assertEqual(await self.gw.run(market, "ask", "prompt", "private topic", callback), "Answer")
        self.assertEqual(attest.await_count, 3)
        first, second, third = connect.call_args_list
        self.assertEqual(first.args[0], second.args[0])
        self.assertIn("agent=telegram_india_read", first.args[0])
        self.assertIn("agent=telegram_us_read", third.args[0])
        self.assertNotEqual(first.args[0].split("session_id=")[1], third.args[0].split("session_id=")[1])
        self.assertNotIn("private", first.args[0])
        self.assertNotIn(TOKEN, first.args[0])
        self.assertIsNone(first.kwargs["proxy"])
        callback.assert_not_awaited()

    async def test_read_and_cross_market_approval_are_rejected(self):
        for role, market in (("status", "india"), ("ask", "india"), ("preview", "us")):
            wire, callback = Wire(approval_request()), AsyncMock(return_value=True)
            with self.assertRaises(gateway.GatewayError):
                await self.gw._turn(wire, market, role, "prompt", callback)
            callback.assert_not_awaited()
            self.assertEqual([x["type"] for x in wire.sent], ["message"])

    async def test_duplicate_approval_never_forwarded(self):
        wire = Wire(approval_request(), approval_request(request_id="request-2"))
        callback = AsyncMock(return_value=True)
        with self.assertRaises(gateway.GatewayError):
            await self.gw._turn(wire, "india", "preview", "prompt", callback)
        callback.assert_awaited_once()
        self.assertEqual(wire.sent[1], {"type": "approval_response", "request_id": "request-1", "decision": "approve"})
        self.assertEqual(len(wire.sent), 2)

    async def test_timeout_and_non_boolean_consent_deny(self):
        async def late():
            raise TimeoutError

        for callback in (late, AsyncMock(return_value=1)):
            wire = Wire(approval_request())
            reply = await self.gw._turn(wire, "india", "preview", "prompt", callback)
            self.assertIn("not approved", reply)
            self.assertEqual(wire.sent[1]["decision"], "deny")

    async def test_unapproved_or_secret_bearing_frames_are_not_forwarded(self):
        callback = AsyncMock()
        wire = Wire({"type": "done", "content": "Fake success"})
        with self.assertRaises(gateway.GatewayError):
            await self.gw._turn(wire, "india", "preview", "prompt", callback)
        wire = Wire({"type": "error", "message": TOKEN})
        with self.assertRaises(gateway.GatewayError) as error:
            await self.gw._turn(wire, "india", "ask", "prompt", callback)
        self.assertNotIn(TOKEN, str(error.exception))
        wire = Wire({"type": "done", "content": TOKEN})
        self.assertEqual(await self.gw._turn(wire, "india", "ask", "prompt", callback), "[redacted]")
        callback.assert_not_awaited()

    async def test_status_uses_current_tool_result_not_model_answer(self):
        done = {"type": "done", "content": "Accepted watchlist: INVENTED."}
        call, result = evidence_frames("status")
        for frames in ((done,), (result, done), (call, done), (call, {**result, "id": "other"}, done),
                       (call, {**result, "output": "Upstream error"}, done),
                       (call, {**result, "isError": True}, done),
                       (*evidence_frames("status", portfolioId=PORTFOLIOS["us"]), done),
                       ({**call, "args": {"mode": "scheduled", "expectedSession": "2099-01-05"}}, result, done)):
            with self.assertRaises(gateway.GatewayError):
                await self.gw._turn(Wire(*frames), "india", "status", "prompt", AsyncMock())
        self.assertEqual(await self.gw._turn(Wire(call, result, done), "india", "status", "prompt", AsyncMock()),
                         "Accepted watchlist for 2099-01-05: CUPID.")

    async def test_preview_requires_exact_approval_and_single_unpublished_result(self):
        request = approval_request()
        done = {"type": "done", "content": "Published successfully: INVENTED."}
        call, result = evidence_frames("preview")
        for frames in ((request, done), (call, result, done), (request, call, result, call, result, done),
                       (request, {**call, "args": {}}, result, done),
                       (request, *evidence_frames("preview", published=True), done),
                       (request, *evidence_frames("preview", published=0), done)):
            with self.assertRaises(gateway.GatewayError):
                await self.gw._turn(Wire(*frames), "india", "preview", "prompt", AsyncMock(return_value=True))
        callback = AsyncMock(return_value=True)
        with self.assertRaises(gateway.GatewayError):
            malformed = {**request, "arguments_summary": "mode: force, extra: true"}
            await self.gw._turn(Wire(malformed), "india", "preview", "prompt", callback)
        callback.assert_not_awaited()
        self.assertEqual(await self.gw._turn(Wire(request, call, result, done), "india", "preview", "prompt", callback),
                         "Unpublished preview for 2099-01-05: NEW.")
        callback.assert_awaited_once()

    def test_digest_ignores_only_pairing_token_rotation(self):
        cfg = {"gateway": {"paired_tokens": ["one"], "require_pairing": True}}
        digest = gateway.config_fingerprint(cfg)
        cfg["gateway"]["paired_tokens"] = ["two"]
        self.assertEqual(gateway.config_fingerprint(cfg), digest)
        cfg["gateway"]["require_pairing"] = False
        self.assertNotEqual(gateway.config_fingerprint(cfg), digest)

    def test_reload_and_drift_checks_reject_pending_authority_change(self):
        status = {"pending_reload": False, "application": {"truncated": False,
                  "published_revision": {"epoch": "epoch", "sequence": 1}, "records": [
                      {"outcome": "queued_for_reload", "path": ["gateway", "paired_tokens"]},
                  ]}}
        self.assertEqual(gateway._revision(status)["sequence"], 1)
        status["application"]["records"][0]["path"] = ["agents"]
        with self.assertRaises(gateway.GatewayError):
            gateway._revision(status)

    def test_child_cannot_inherit_privileged_tool_opt_ins(self):
        executable = os.path.abspath("fixture-executable")
        portfolio = PORTFOLIOS["india"]
        with patch.dict(os.environ, {"MARKETEDGE_PAPER_MARKET": "india",
                                     "MARKETEDGE_PAPER_PORTFOLIO_ID": portfolio,
                                     "MARKETEDGE_PAPER_EXEC_CLIENT_SECRET": TOKEN,
                                     "MARKETEDGE_FOUNDRY_API_KEY": TOKEN,
                                     "MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST": "1",
                                     "MARKETEDGE_PAPER_POSITION_ACTIONS": "list,enter",
                                     "MARKETEDGE_TELEGRAM_GATEWAY_TOKEN": TOKEN}), \
                patch.object(gateway.os, "execve") as execute:
            gateway._launch_child(executable, "india", "read", portfolio)
        path, args, env = execute.call_args.args
        self.assertEqual((path, args), (executable, [executable, "paper-mcp"]))
        self.assertEqual(env["MARKETEDGE_PAPER_CHAT_PREVIEW"], "0")
        self.assertEqual(env["MARKETEDGE_PAPER_PORTFOLIO_ID"], portfolio)
        self.assertNotIn("MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST", env)
        self.assertNotIn("MARKETEDGE_PAPER_POSITION_ACTIONS", env)
        self.assertNotIn("MARKETEDGE_TELEGRAM_GATEWAY_TOKEN", env)
        self.assertNotIn("MARKETEDGE_PAPER_EXEC_CLIENT_SECRET", env)
        self.assertNotIn("MARKETEDGE_FOUNDRY_API_KEY", env)

    def test_child_rejects_mismatched_environment_before_exec(self):
        executable = os.path.abspath("fixture-executable")
        for binding in ({"MARKETEDGE_PAPER_MARKET": "us", "MARKETEDGE_PAPER_PORTFOLIO_ID": PORTFOLIOS["india"]},
                        {"MARKETEDGE_PAPER_MARKET": "india", "MARKETEDGE_PAPER_PORTFOLIO_ID": PORTFOLIOS["us"]},
                        {}):
            with patch.dict(os.environ, binding, clear=True), patch.object(gateway.os, "execve") as execute:
                with self.assertRaises(gateway.GatewayError):
                    gateway._launch_child(executable, "india", "read", PORTFOLIOS["india"])
                execute.assert_not_called()


if __name__ == "__main__":
    unittest.main()
