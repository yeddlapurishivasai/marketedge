import asyncio
import dataclasses
import json
import tempfile
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread
from unittest.mock import AsyncMock, Mock

from bot import Bot, BotFailure, parse
from listener import Listener, Route, deliver
from progress import Progress


BOT = 123456
OWNER = 750
GROUP = -10012345
TOPIC = 7
ROUTE = Route("i1", "p1", "india", BOT, 2, 4, OWNER, GROUP, TOPIC)
TOKEN = f"{BOT}:synthetic_credential_never_log"


def update(uid=1, text="/status@FixtureBot", sender=OWNER, topic=TOPIC):
    return {"update_id": uid, "message": {"date": int(time.time()), "message_id": uid + 100,
            "from": {"id": sender, "is_bot": False}, "text": text, "message_thread_id": topic,
            "is_topic_message": True, "chat": {"type": "supergroup", "is_forum": True, "id": GROUP}}}


def callback(uid, choice, mid=900, sender=OWNER, topic=TOPIC):
    msg = update(uid, topic=topic)["message"]
    msg.update({"message_id": mid, "from": {"id": BOT, "is_bot": True}})
    return {"update_id": uid, "callback_query": {"message": msg, "data": choice,
            "id": str(uid), "from": {"id": sender, "is_bot": False}}}


class FixtureGateway:
    def __init__(self):
        self.calls, self.paid = [], 0

    async def run(self, market, intent, prompt, key, approval):
        self.calls.append((market, intent, prompt, key))
        if intent != "preview":
            # Even a hostile model attempting a force call cannot obtain an ask/status approval.
            assert not await approval()
            return "Status CUPID."
        if await approval():
            assert not await approval()  # one request cannot authorize another tool call
            self.paid += 1
            return "Unpublished proposal: MANKIND."
        return "Denied."


class ListenerTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.s = Progress(self.temp.name, BOT)
        self.b = AsyncMock()
        self.b.id = BOT
        self.b.send.return_value = 900
        self.bindings = AsyncMock()
        self.bindings.permits = Mock(side_effect=lambda msg: msg.sender == OWNER)
        self.route = ROUTE
        self.bindings.resolve.side_effect = lambda sender, group, topic: (
            self.route if (sender, group, topic) == (OWNER, GROUP, TOPIC) else None)
        self.gateway = FixtureGateway()
        self.l = Listener(self.b, "FixtureBot", self.s, self.bindings, self.gateway, approval_seconds=.35)

    async def asyncTearDown(self):
        await self.l.stop()
        self.s.close()
        self.temp.cleanup()

    async def test_unverified_users_other_topics_bots_and_forwarded_messages_never_reach_gateway(self):
        for i, patch in enumerate([
            {"from": {"id": 234, "is_bot": False}}, {"from": {"id": OWNER, "is_bot": True}},
            {"sender_chat": {"id": GROUP}}, {"is_topic_message": False}, {"message_thread_id": 1},
            {"chat": {"id": -123, "type": "supergroup", "is_forum": True}}, {"message_thread_id": 8},
            {"forward_origin": {}}, {"text": "Unaddressed free text"}, {"text": "/status@OtherBot"},
            {"text": "/publish"}, {"text": "/ask " + TOKEN}, {"text": "/ask /link " + "A" * 40},
            {"date": int(time.time()) - 3600},
        ]):
            u = update(i + 1)
            u["message"].update(patch)
            await self.l.intake(u)
        self.assertFalse(self.l.turns)
        self.assertEqual(self.gateway.calls, [])
        self.b.send.assert_not_awaited()

    async def test_reply_only_to_our_bot_current_topic_and_distinct_conversation(self):
        u = update(text="Explain today's list")
        u["message"]["reply_to_message"] = {"chat": {"id": GROUP}, "message_thread_id": TOPIC,
                                            "from": {"id": BOT, "is_bot": True}, "text": "secret quoted history"}
        self.assertIsNone(parse(update(text="hello"), BOT, "FixtureBot"))
        await self.l.intake(u)
        await asyncio.gather(*self.l.turns.values())
        self.assertEqual(self.gateway.calls, [("india", "ask", "Explain today's list", ROUTE.session())])
        self.assertNotEqual(ROUTE.session(), dataclasses.replace(ROUTE, version=9).session())
        self.assertNotEqual(ROUTE.session(), dataclasses.replace(ROUTE, market="us", topic=12).session())
        u["message"]["reply_to_message"]["message_thread_id"] = TOPIC + 1
        self.assertIsNone(parse(u, BOT, "FixtureBot"))

    async def start_preview(self):
        await self.l.intake(update(text="/preview"))
        await asyncio.sleep(.01)
        self.assertEqual(len(self.l.pending), 1)
        buttons = self.b.send.await_args.args[3]
        self.assertEqual(self.gateway.paid, 0)
        return tuple(b["callback_data"] for b in buttons)

    async def test_nonce_scope_and_single_approval(self):
        yes, _ = await self.start_preview()
        for uid, kwargs in [(2, {"mid": 905}), (3, {"sender": OWNER + 1}), (4, {"topic": TOPIC + 1})]:
            await self.l.intake(callback(uid, yes, **kwargs))
            self.assertEqual(self.gateway.paid, 0)
            self.b.answer.assert_not_awaited()
        await self.l.intake(callback(5, yes))
        await asyncio.gather(*self.l.turns.values())
        await self.l.intake(callback(6, yes))
        self.assertEqual(self.gateway.paid, 1)
        self.assertEqual(self.b.send.await_args.args[:2], (GROUP, TOPIC))
        self.assertIn("Unpublished", self.b.send.await_args.args[2])
        self.assertEqual(self.b.answer.await_count, 1)

    async def test_deny_timeout_and_restart_fail_closed(self):
        _, no = await self.start_preview()
        await self.l.intake(callback(2, no))
        await asyncio.gather(*self.l.turns.values())
        self.assertEqual(self.gateway.paid, 0)
        self.s.close()
        self.s = self.l.progress = Progress(self.temp.name, BOT)
        self.assertEqual(self.s.offset(), 3)
        await self.l.intake(update(1, "/preview"))
        await self.l.intake(callback(2, no))
        self.assertEqual(len(self.gateway.calls), 1)
        self.assertFalse(self.l.pending)

    async def test_disabled_or_rebound_before_approval_cannot_dispatch_or_redirect(self):
        yes, _ = await self.start_preview()
        self.route = dataclasses.replace(ROUTE, version=ROUTE.version + 1)
        await self.l.intake(callback(2, yes))
        await asyncio.gather(*self.l.turns.values())
        self.assertEqual(self.gateway.paid, 0)
        self.assertEqual(self.b.send.await_count, 1)  # original challenge only

    async def test_private_link_only_and_verified_topic_binding(self):
        u = update(text="/start " + "1" * 40)
        msg = u["message"]
        msg.pop("message_thread_id")
        msg["chat"] = {"type": "private", "id": OWNER}
        await self.l.intake(u)
        self.assertEqual(self.bindings.link.await_args.args[0].command, "link")
        await self.l.intake(update(2, "/bind " + "2" * 40))
        self.assertEqual(self.bindings.link.await_args.args[0].command, "bind")
        await self.l.intake(update(3, "/link " + "3" * 40))
        self.assertEqual(self.bindings.link.await_count, 2)
        self.assertEqual(self.gateway.calls, [])

    async def test_unexpected_error_is_observable_without_printing_token_or_question(self):
        self.gateway.run = AsyncMock(side_effect=RuntimeError(f"untrusted URL /bot{TOKEN}/; private question"))
        with self.assertLogs("paper.telegram", "ERROR") as captured:
            await self.l.intake(update())
            await asyncio.sleep(.02)
        logs = "\n".join(captured.output)
        self.assertIn("terminated unexpectedly", logs)
        self.assertNotIn(TOKEN, logs)
        self.assertNotIn("private question", logs)

    async def test_expired_reply_and_duplicate_local_consumer(self):
        yes, _ = await self.start_preview()
        await asyncio.gather(*self.l.turns.values())
        await self.l.intake(callback(2, yes))
        self.assertEqual(self.gateway.paid, 0)
        with self.assertRaises(OSError):
            Progress(self.temp.name, BOT)

    async def test_old_offset_no_longer_pins_randomized_update_ids(self):
        self.s.take(3000)
        self.assertEqual(self.s.unconfirmed(), 3001)
        self.s.observe(3001)
        self.assertIsNone(self.s.unconfirmed())
        self.s.observe(0)  # API's no-updates-for-a-week reset.
        self.assertEqual(self.s.offset(), 0)
        self.assertTrue(self.s.take(19))
        self.s.observe(0)  # Authoritative zero also fences unconfirmed progress.
        self.assertIsNone(self.s.unconfirmed())
        self.assertEqual(self.s.offset(), 0)


class OutboxTests(unittest.IsolatedAsyncioTestCase):
    async def test_ack_only_never_resend_an_ambiguous_request(self):
        for failure, outcome in [(None, "sent"), (BotFailure("rate limited", 45), "retry"),
                                 (BotFailure("uncertain"), "uncertain"), (BotFailure("rejected"), "failed")]:
            bot = AsyncMock()
            api = AsyncMock()
            api.bot_version = 2
            claim = api.claim.return_value
            send = api.begin.return_value
            send.chat_id, send.message_thread_id, send.text, send.bot_version = GROUP, TOPIC, "watchlist", 2
            send.entities = ()
            bot.send.side_effect = failure
            await deliver(bot, api)
            bot.send.assert_awaited_once_with(GROUP, TOPIC, "watchlist")
            api.ack.assert_awaited_once_with(claim, outcome, 45 if outcome == "retry" else None)
        api.begin.return_value = None
        bot.send.reset_mock()
        await deliver(bot, api)
        bot.send.assert_not_awaited()

    async def test_formatted_delivery_preserves_entities(self):
        bot, api = AsyncMock(), AsyncMock()
        api.bot_version = 2
        send = api.begin.return_value
        send.chat_id, send.message_thread_id, send.text, send.bot_version = GROUP, TOPIC, "Paper\n\nNone.", 2
        send.entities = ({"type": "bold", "offset": 0, "length": 5},)
        await deliver(bot, api)
        bot.send.assert_awaited_once_with(GROUP, TOPIC, send.text, entities=send.entities)
        api.ack.assert_awaited_once_with(api.claim.return_value, "sent", None)


class LocalBotContract(unittest.IsolatedAsyncioTestCase):
    async def test_fixed_endpoint_allowed_updates_429_ambiguous_and_token_safe_error(self):
        class Fake(BaseHTTPRequestHandler):
            cases = []
            posts = []

            def do_POST(self):
                self.posts.append((self.path, json.loads(self.rfile.read(int(self.headers["Content-Length"])))))
                code, payload = self.cases.pop(0)
                self.send_response(code)
                self.end_headers()
                self.wfile.write(json.dumps(payload).encode())

            def log_message(self, *_):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Fake)
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            bot = Bot(TOKEN, fixture_origin=f"http://127.0.0.1:{server.server_port}")
            Fake.cases.extend([
                (200, {"ok": True, "result": {"id": BOT, "is_bot": True, "username": "FixtureBot"}}),
                (200, {"ok": True, "result": []}),
                (429, {"ok": False, "error_code": 429, "parameters": {"retry_after": 15}, "description": TOKEN}),
                (500, {"ok": False, "description": TOKEN}),
            ])
            self.assertEqual(await bot.identify(), "FixtureBot")
            self.assertEqual(await bot.poll(72), [])
            self.assertEqual(Fake.posts[-1][1], {"offset": 72, "timeout": 15, "limit": 25,
                                                  "allowed_updates": ["message", "callback_query"]})
            for kind in ("rate limited", "uncertain"):
                with self.assertRaises(BotFailure) as error:
                    await bot.send(GROUP, TOPIC, TOKEN)
                self.assertEqual(error.exception.kind, kind)
                self.assertNotIn(TOKEN, str(error.exception))
                self.assertNotIn(TOKEN, Fake.posts[-1][1]["text"])
                self.assertEqual(Fake.posts[-1][1]["message_thread_id"], TOPIC)
            self.assertEqual(len(Fake.posts), 4)
            text = "\U0001f600\nPaper\n\n" + "A" * 2000
            entities = [{"type": "bold", "offset": 3, "length": 5}]
            Fake.cases.append((200, {"ok": True, "result": {
                "chat": {"id": GROUP}, "message_thread_id": TOPIC, "message_id": 55}}))
            await bot.send(GROUP, TOPIC, text, entities=entities)
            self.assertEqual(Fake.posts[-1][1]["text"], text)
            self.assertEqual(Fake.posts[-1][1]["entities"], entities)
            self.assertNotIn("parse_mode", Fake.posts[-1][1])
            count = len(Fake.posts)
            for invalid in [
                [{"type": "bold", "offset": 1, "length": 1}],
                [{"type": "bold", "offset": 3, "length": 9999}],
                [{"type": "text_link", "offset": 3, "length": 5}],
                [{"type": "bold", "offset": True, "length": 5}],
            ]:
                with self.assertRaises(BotFailure):
                    await bot.send(GROUP, TOPIC, text, entities=invalid)
            self.assertEqual(len(Fake.posts), count)
        finally:
            await asyncio.to_thread(server.shutdown)
            server.server_close()
            thread.join(2)


if __name__ == "__main__":
    unittest.main()
