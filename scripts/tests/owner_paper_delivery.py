"""Drain committed SQL deliveries through the real listener and Bot HTTP sender."""
import asyncio
import http.client
import json
import sys
import tempfile
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread
from unittest.mock import patch
from urllib.parse import urlsplit


ROOT, origin, portfolio_id, listener_id, bot_id = sys.argv[1:]
sys.path.insert(0, str(Path(ROOT) / "src" / "MarketEdge.Claw" / "telegram"))
from bot import Bot
from control_api import AdapterSession, ControlApi, EntraCredential
from daemon import ActiveBindings
from listener import deliver
from progress import Progress

TOKEN = f"{int(bot_id)}:synthetic_fixture_only_abcd"


class MockTelegram(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path != f"/bot{TOKEN}/sendMessage":
            self.send_error(404)
            return
        self.server.posts.append(body)
        reply = json.dumps({"ok": True, "result": {
            "message_id": len(self.server.posts),
            "chat": {"id": body["chat_id"]},
            "message_thread_id": body["message_thread_id"],
        }}).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(reply)))
        self.end_headers()
        self.wfile.write(reply)

    def log_message(self, *_):
        pass


class SqlSettings:
    """Replace only the native settings MCP process with the same SQL-backed settings contract."""

    def __init__(self, base, portfolio):
        parsed = urlsplit(base)
        if parsed.scheme != "http" or parsed.netloc != f"127.0.0.1:{parsed.port}" or parsed.path:
            raise ValueError("Expected the loopback SQL fixture")
        self.port = parsed.port
        self.portfolios = {"india": portfolio}

    def read_route(self, portfolio):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
        try:
            conn.request("GET", f"/api/portfolios/{portfolio}/agent/telegram/settings")
            response = conn.getresponse()
            payload = response.read()
            if response.status != 200:
                raise RuntimeError(f"Fixture settings lookup returned {response.status}")
            return json.loads(payload)
        finally:
            conn.close()

    async def matches(self, route):
        if self.portfolios.get(route.market) != route.portfolio:
            return False
        current = await asyncio.to_thread(self.read_route, route.portfolio)
        return current["enabled"] is True and (
            current["portfolioId"], current["market"], current["revision"], current["chatId"], current["topicId"]
        ) == (route.portfolio, route.market, route.version, route.group, route.topic)


async def run():
    with ThreadingHTTPServer(("127.0.0.1", 0), MockTelegram) as server:
        server.posts = []
        thread = Thread(target=server.serve_forever)
        thread.start()
        try:
            bot = Bot(TOKEN, fixture_origin=f"http://127.0.0.1:{server.server_port}")
            settings = SqlSettings(origin, portfolio_id)
            creds = EntraCredential(*(str(uuid.uuid4()) for _ in range(3)), "synthetic-only")
            api = ControlApi(origin, settings.portfolios, creds, listener_id)
            session = AdapterSession(int(bot_id), 1, 0, None, (), TOKEN)
            with patch.object(api._token, "get", return_value="synthetic-workload"), tempfile.TemporaryDirectory() as state:
                progress = Progress(state, session.bot_id)
                try:
                    bindings = ActiveBindings(api, session, settings, listener_id, progress)
                    for _ in range(3):
                        if not await deliver(bot, bindings):
                            raise AssertionError("Expected another committed receipt")
                    for _ in range(2):
                        if await deliver(bot, bindings):
                            raise AssertionError("A replay queued an extra delivery")
                finally:
                    progress.close()
            print(json.dumps(server.posts))
        finally:
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    asyncio.run(run())
