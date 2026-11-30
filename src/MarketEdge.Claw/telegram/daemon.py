"""Foreground, outbound-only Telegram sidecar. See transport.example.json before provisioning."""
import argparse
import asyncio
import json
import logging
import sys
import uuid
from dataclasses import dataclass
from pathlib import Path

# Supports `python -IB /installed/path/daemon.py`; never import from the CWD.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from bot import Bot, BotFailure
from control_api import ControlApi, ControlApiError, EntraCredential
from gateway import Gateway, GatewayError
from listener import Listener, Route, deliver
from private_file import check_private
from progress import Progress
from settings_mcp import SettingsError, SettingsMcp


LOG = logging.getLogger("paper.telegram")


@dataclass(frozen=True)
class CheckedSend:
    bot_version: int
    chat_id: int
    message_thread_id: int
    text: str
    original: Route | None
    entities: tuple[dict, ...] = ()


def configuration(path):
    p = check_private(path)
    check_private(p.parent)
    if not p.is_file() or p.stat().st_size > 32768:
        raise ValueError("Expected a small protected transport configuration file")
    config = json.loads(p.read_bytes())
    if config.get("enabled") is not True:
        raise ValueError("Telegram listener not enabled")
    return config


class ActiveBindings:
    def __init__(self, api, session, mcp, integration, cursor):
        self.api, self.session, self.mcp, self.integration, self.cursor = api, session, mcp, integration, cursor
        self.bot_version = session.bot_version
        self.latest = session
        self._beat_lock = asyncio.Lock()
        self._cursor_reset = False

    async def beat(self, *, checkpoint=False):
        async with self._beat_lock:
            if self._cursor_reset:
                raise BotFailure("update cursor reset")
            offset = self.cursor.unconfirmed() if checkpoint else None
            beat = await asyncio.to_thread(self.api.heartbeat, self.bot_version, offset)
            if beat.bot_version != self.bot_version or beat.bot_id != self.session.bot_id:
                raise BotFailure("listener lease or credential changed")
            self.latest = beat
            if beat.next_offset == 0 and self.cursor.offset() != 0:
                # The server may reject even the offset just submitted. Discard its
                # pending update/batch; only a new session may poll the new epoch.
                self.cursor.observe(0)
                self._cursor_reset = True
                raise BotFailure("update cursor reset")
            if offset is not None and beat.next_offset != offset:
                # Intake must never act on an update not checkpointed under this SQL lease.
                raise BotFailure("update cursor not acknowledged")
            if checkpoint:
                self.cursor.observe(beat.next_offset)
            return beat

    def permits(self, incoming):
        if incoming.command == "link":
            return True  # Private, one-time owner challenge, never a gateway dispatch.
        if incoming.sender != self.latest.linked_sender_id:
            return False
        if incoming.command == "bind":
            return True  # Linked owner presenting the new topic challenge.
        return any(r.chat_id == incoming.group and r.topic_id == incoming.topic
                   and self.mcp.portfolios.get(r.market) == r.portfolio_id for r in self.latest.routes)

    async def heartbeat(self):
        await self.beat(checkpoint=True)
        return True

    async def resolve(self, sender, group, topic):
        beat = await self.beat()
        route = self.route(beat, sender, group, topic)
        return route if route and await self.mcp.matches(route) else None

    def route(self, beat, sender, group, topic):
        if sender is None or beat.linked_sender_id != sender:
            return None
        routes = [r for r in beat.routes if r.chat_id == group and r.topic_id == topic]
        if len(routes) != 1:
            return None
        r = routes[0]
        if self.mcp.portfolios.get(r.market) != r.portfolio_id:
            return None
        return Route(self.integration, r.portfolio_id, r.market, beat.bot_id, self.bot_version,
                     r.revision, sender, group, topic)

    async def link(self, msg):
        if msg.command == "bind":
            beat = await self.beat()
            if beat.linked_sender_id != msg.sender:
                return
        await asyncio.to_thread(self.api.verify, self.bot_version, msg.text, msg.sender, msg.group, msg.topic or None)

    async def claim(self):
        return await asyncio.to_thread(self.api.claim_outbox, self.bot_version)

    async def begin(self, claim):
        before = await self.beat()
        msg = await asyncio.to_thread(self.api.begin_outbox, claim)
        if msg is None:
            return None
        # begin atomically checks the persisted delivery's original version/destination.
        # Fence any subsequent rebind against the pre-begin mapping, not a new destination.
        route = self.route(before, before.linked_sender_id, msg.chat_id, msg.message_thread_id)
        if route and (route.portfolio, route.version, route.bot_version) != (
            msg.portfolio_id, msg.route_version, msg.bot_version
        ):
            route = None
        return CheckedSend(msg.bot_version, msg.chat_id, msg.message_thread_id, msg.text, route, msg.entities)

    async def destination_current(self, delivery):
        if delivery.original is None:
            return False
        return delivery.original == await self.resolve(delivery.original.sender, delivery.chat_id, delivery.message_thread_id)

    async def ack(self, claim, outcome, retry):
        await asyncio.to_thread(self.api.ack_outbox, claim, outcome, retry_after_seconds=retry)


async def notifications(bot, bindings):
    while True:
        done = await deliver(bot, bindings)
        await asyncio.sleep(.2 if done else 5)


async def operate(config, *, check_settings=False):
    creds = config["transport"]
    cred = EntraCredential(creds["tenantId"], creds["clientId"], creds["apiAppId"], creds["clientSecret"])
    # Provision this directory explicitly; do not create a service user's state under a
    # permissive or inherited ACL.
    state = check_private(config["stateDirectory"])
    if not state.is_dir():
        raise ValueError("Expected a private listener state directory")
    mcp = SettingsMcp(config["settingsBinary"], config["apiBase"], config["markets"])
    # This identity is unique per process (never inherited by another simultaneous listener).
    listener_id = str(uuid.uuid4())
    api = ControlApi(config["apiBase"], mcp.portfolios, cred, listener_id)
    gateway = await Gateway.from_env(mcp.portfolios)
    if check_settings:
        for market in mcp.portfolios:
            await mcp.read(market)  # Prove both planner bindings before acquiring the bot lease.
    backoff = 2
    while True:
        cursor = None
        listener = None
        tasks = []
        delay = backoff
        try:
            session = await asyncio.to_thread(api.session)
            bot = Bot(session.token)
            if bot.id != session.bot_id:
                raise BotFailure("bot identity mismatch")
            cursor = Progress(config["stateDirectory"], bot.id)
            cursor.observe(session.next_offset)
            username = await bot.identify()
            bindings = ActiveBindings(api, session, mcp, cred.tenant_id + "/" + cred.client_id, cursor)
            listener = Listener(bot, username, cursor, bindings, gateway)
            tasks = [asyncio.create_task(listener.poll()), asyncio.create_task(notifications(bot, bindings))]
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        except (ControlApiError, BotFailure, GatewayError, SettingsError, OSError) as exc:
            # Never render an exception, request URI, message body, token, or paired credentials in logs.
            LOG.warning("Telegram listener unavailable (%s); retrying after backoff", type(exc).__name__)
            delay = max(backoff, (exc.retry_after or 0) if isinstance(exc, (ControlApiError, BotFailure)) else 0)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            if listener:
                await listener.stop()
            if cursor:
                cursor.close()
        await asyncio.sleep(delay)
        backoff = min(backoff * 2, 60)


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    parser = argparse.ArgumentParser(description="Run one outbound Telegram listener, using an independently restricted paired gateway.")
    parser.add_argument("config", help="absolute path to an owner-only transport JSON file; see transport.example.json")
    args = parser.parse_args()
    try:
        asyncio.run(operate(configuration(args.config)))
    except KeyboardInterrupt:
        pass
    except Exception as exc:
        raise SystemExit(f"Telegram listener stopped ({type(exc).__name__}); check protected configuration and service logs.") from None
