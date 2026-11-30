import asyncio
import json
import tempfile
import unittest
import uuid
from dataclasses import replace
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread
from unittest.mock import AsyncMock, Mock, patch

from bot import BotFailure
from control_api import AdapterHeartbeat, Binding, ControlApi, Delivery, EntraCredential
from daemon import ActiveBindings
from listener import deliver
from progress import Progress
from test_listener import BOT, GROUP, OWNER, TOKEN, TOPIC


PORTFOLIO = "17100000-0000-4000-8000-000000000001"


class FixtureApi(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        s = self.server
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.headers.get("Authorization") != "Bearer synthetic-workload" or data.pop("listenerId", None) != s.listener:
            self.send_error(403)
            return
        path = self.path
        route = {"portfolioId": PORTFOLIO, "market": "india", "enabled": s.enabled,
                 "botVersion": 3, "routeVersion": 5, "chatId": str(GROUP), "messageThreadId": TOPIC}
        result = {"botUserId": str(BOT), "botVersion": 3, "nextOffset": s.offset,
                  "linkedSenderId": str(OWNER), "routes": [route]}
        if path == "/api/telegram/transport/session" and not data:
            result["token"] = TOKEN
        elif path == "/api/telegram/transport/heartbeat" and data.pop("botVersion", None) == 3:
            proposed = data.pop("nextOffset", None)
            s.proposed.append(proposed)
            s.offset = 0 if s.reset else max(s.offset, proposed or 0)
            s.reset = False
            assert not data
            result["nextOffset"] = s.offset
        elif path == "/api/telegram/transport/verify":
            s.proofs.append(data)
            self.send_response(204)
            self.end_headers()
            return
        else:
            self.send_error(400)
            return
        self.send_response(200)
        self.end_headers()
        self.wfile.write(json.dumps(result).encode())


class ControlToListener(unittest.IsolatedAsyncioTestCase):
    async def test_send_rechecks_immutable_begin_binding_even_if_topic_is_reused(self):
        bound = Binding(PORTFOLIO, "india", GROUP, TOPIC, 5)
        before = AdapterHeartbeat(BOT, 3, 21, OWNER, (bound,))
        valid = Delivery(GROUP, TOPIC, "fixture", 3, PORTFOLIO, 5,
                         ({"type": "bold", "offset": 0, "length": 7},))
        other = "17100000-0000-4000-8000-000000000002"
        for label, outgoing, latest, expected in [
                ("match", valid, before, "sent"),
                ("foreign portfolio", replace(valid, portfolio_id=other), before, "failed"),
                ("old revision", replace(valid, route_version=4), before, "failed"),
                ("rebound after begin", valid, replace(before, routes=(replace(bound, revision=6),)), "failed")]:
            with self.subTest(label=label), tempfile.TemporaryDirectory() as state:
                cursor = Progress(state, BOT)
                try:
                    api, bot, mcp = Mock(), AsyncMock(), AsyncMock()
                    api.heartbeat.side_effect = [before, latest]
                    api.begin_outbox.return_value = outgoing
                    mcp.portfolios = {"india": PORTFOLIO}
                    mcp.matches.return_value = True
                    bindings = ActiveBindings(api, before, mcp, "integration", cursor)
                    await deliver(bot, bindings)
                    api.ack_outbox.assert_called_once_with(api.claim_outbox.return_value, expected,
                                                           retry_after_seconds=None)
                    if expected == "sent":
                        bot.send.assert_awaited_once_with(GROUP, TOPIC, valid.text, entities=valid.entities)
                        mcp.matches.assert_awaited_once()
                    else:
                        bot.send.assert_not_awaited()
                finally:
                    cursor.close()

    async def test_real_transport_wire_names_link_proof_offset_and_route_cross_check(self):
        s = ThreadingHTTPServer(("127.0.0.1", 0), FixtureApi)
        s.enabled, s.offset, s.listener, s.proofs = True, 8, str(uuid.uuid4()), []
        s.reset, s.proposed = False, []
        thread = Thread(target=s.serve_forever, daemon=True)
        thread.start()
        try:
            cred = EntraCredential(str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4()), "synthetic-only")
            api = ControlApi(f"http://127.0.0.1:{s.server_port}", {"india": PORTFOLIO}, cred, s.listener)
            with patch.object(api._token, "get", return_value="synthetic-workload"), tempfile.TemporaryDirectory() as state:
                session = await asyncio.to_thread(api.session)
                self.assertEqual((session.token, session.next_offset), (TOKEN, 8))
                cursor = Progress(state, BOT)
                try:
                    mcp = AsyncMock()
                    mcp.portfolios = {"india": PORTFOLIO}
                    mcp.matches.return_value = True
                    b = ActiveBindings(api, session, mcp, "integration", cursor)
                    self.assertTrue(await b.heartbeat())
                    self.assertEqual(cursor.offset(), 8)
                    cursor.take(20)
                    self.assertTrue(await b.heartbeat())
                    self.assertEqual(s.offset, 21)
                    self.assertIsNone(await b.resolve(OWNER + 1, GROUP, TOPIC))
                    mcp.matches.assert_not_awaited()
                    route = await b.resolve(OWNER, GROUP, TOPIC)
                    self.assertEqual((route.portfolio, route.bot_version, route.version), (PORTFOLIO, 3, 5))
                    mcp.matches.return_value = False
                    self.assertIsNone(await b.resolve(OWNER, GROUP, TOPIC))
                    s.enabled = False
                    self.assertIsNone(await b.resolve(OWNER, GROUP, TOPIC))
                    await asyncio.to_thread(api.verify, 3, "A" * 40, OWNER, GROUP, TOPIC)
                    self.assertEqual(s.proofs, [{"botVersion": 3, "code": "A" * 40,
                        "senderId": str(OWNER), "chatId": str(GROUP), "messageThreadId": TOPIC,
                        "chatType": "supergroup", "isForum": True}])
                    cursor.take(3000)
                    s.reset = True  # Simulate the server ignoring this stale proposal.
                    with self.assertRaisesRegex(BotFailure, "cursor reset"):
                        await b.heartbeat()
                    self.assertEqual(cursor.offset(), 0)
                    with self.assertRaisesRegex(BotFailure, "cursor reset"):
                        await b.heartbeat()
                    session = await asyncio.to_thread(api.session)
                    cursor.observe(session.next_offset)
                    b = ActiveBindings(api, session, mcp, "integration", cursor)
                    await b.heartbeat()
                    self.assertTrue(cursor.take(2))
                    await b.heartbeat()
                    self.assertEqual(s.proposed[-3:], [3001, None, 3])
                finally:
                    cursor.close()
        finally:
            await asyncio.to_thread(s.shutdown)
            s.server_close()
            thread.join(2)
