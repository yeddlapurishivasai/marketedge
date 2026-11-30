"""Loopback Bot API round trip with actual poll/send functions and a deterministic paired-agent double."""
import asyncio
import json
import tempfile
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread
from unittest.mock import AsyncMock, Mock

from bot import Bot
from listener import Listener, deliver
from progress import Progress
from test_listener import BOT, GROUP, OWNER, ROUTE, TOKEN, TOPIC, FixtureGateway, callback, update


class FixtureBotApi(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        assert self.path.startswith(f"/bot{TOKEN}/")
        method = self.path.rsplit("/", 1)[1]
        payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        s = self.server
        if method == "getMe":
            result = {"id": BOT, "is_bot": True, "username": "FixtureBot"}
        elif method == "getUpdates":
            s.offsets.append(payload["offset"])
            result = list(s.updates)
            s.updates.clear()
            time.sleep(.025)
        elif method == "sendMessage":
            assert (payload["chat_id"], payload["message_thread_id"]) == (GROUP, TOPIC)
            s.sent.append(payload)
            mid = len(s.sent)
            if "reply_markup" in payload:
                # Another member copying the callback data must not spend allowance.
                data = payload["reply_markup"]["inline_keyboard"][0][0]["callback_data"]
                s.updates.extend([callback(5, data, mid=mid, sender=OWNER+1), callback(6, data, mid=mid)])
            result = {"chat": {"id": GROUP}, "message_thread_id": TOPIC, "message_id": mid}
        elif method == "answerCallbackQuery":
            result = True
        else:
            raise AssertionError("Unexpected Bot API method")
        self.send_response(200)
        self.end_headers()
        self.wfile.write(json.dumps({"ok": True, "result": result}).encode())


class PollFlowTest(unittest.IsolatedAsyncioTestCase):
    async def test_poll_checkpoint_topic_dispatch_inline_consent_broadcast_and_restart(self):
        s = ThreadingHTTPServer(("127.0.0.1", 0), FixtureBotApi)
        s.updates = [update(1, "/status@FixtureBot", sender=OWNER+1), update(2, "/status@FixtureBot")]
        s.sent, s.offsets = [], []
        thread = Thread(target=s.serve_forever, daemon=True)
        thread.start()
        bot = Bot(TOKEN, fixture_origin=f"http://127.0.0.1:{s.server_port}")
        directory = tempfile.TemporaryDirectory()
        p = Progress(directory.name, BOT)
        bindings = AsyncMock()
        bindings.permits = Mock(side_effect=lambda msg: msg.sender == OWNER)
        bindings.resolve.side_effect = lambda sender, chat, topic: ROUTE if (sender, chat, topic) == (OWNER, GROUP, TOPIC) else None
        bindings.heartbeat.return_value = True
        bindings.bot_version = ROUTE.bot_version
        gateway = FixtureGateway()
        listener = Listener(bot, await bot.identify(), p, bindings, gateway)
        poll = asyncio.create_task(listener.poll())

        async def until(predicate):
            async with asyncio.timeout(6):
                while not predicate():
                    if poll.done():
                        poll.result()
                    await asyncio.sleep(.025)

        try:
            await until(lambda: s.sent and "CUPID" in s.sent[-1]["text"])
            await asyncio.sleep(2)  # distinct owner turn after the per-topic spam guard
            s.updates.extend([update(2, "/preview"), update(4, "/preview@FixtureBot")])
            await until(lambda: "MANKIND" in s.sent[-1]["text"])
            self.assertEqual([(m, i) for m, i, _, _ in gateway.calls], [("india", "status"), ("india", "preview")])
            self.assertEqual(gateway.paid, 1)
            claim = bindings.claim.return_value
            notification = bindings.begin.return_value
            notification.bot_version, notification.chat_id = ROUTE.bot_version, GROUP
            notification.message_thread_id, notification.text = TOPIC, "[India Swing] Approved addition: MANKIND."
            notification.entities = ()
            await deliver(bot, bindings)
            bindings.ack.assert_awaited_once_with(claim, "sent", None)
            self.assertEqual(s.sent[-1]["text"], notification.text)
            self.assertEqual(p.offset(), 7)
            self.assertIn(3, s.offsets)
        finally:
            poll.cancel()
            await asyncio.gather(poll, return_exceptions=True)
            await listener.stop()
            await asyncio.to_thread(s.shutdown)
            s.server_close()
            thread.join(2)
            p.close()
            try:
                restored = Progress(directory.name, BOT)
                try:
                    self.assertFalse(restored.take(6))
                finally:
                    restored.close()
            finally:
                directory.cleanup()
