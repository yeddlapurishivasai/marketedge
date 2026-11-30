"""Telegram intake and approval boundary. Run with daemon.py; no webhook or public listener."""
import asyncio
import hashlib
import json
import logging
import secrets
from dataclasses import astuple, dataclass

from bot import BotFailure, parse
from control_api import ControlApiError
from gateway import GatewayError
from settings_mcp import SettingsError

LOG = logging.getLogger("paper.telegram")


@dataclass(frozen=True)
class Route:
    integration: str
    portfolio: str
    market: str
    bot_id: int
    bot_version: int
    version: int
    sender: int
    group: int
    topic: int

    def session(self):
        # A rebind or rotation gets a new paired conversation, not its predecessor's memory.
        return "tg-" + hashlib.sha256(json.dumps(astuple(self)).encode()).hexdigest()


@dataclass
class Pending:
    route: Route
    future: asyncio.Future
    deadline: float
    message_id: int | None = None


class Listener:
    def __init__(self, bot, username, progress, bindings, gateway, *, approval_seconds=55):
        self.bot, self.username, self.progress = bot, username, progress
        self.bindings, self.gateway = bindings, gateway
        self.approval_seconds = approval_seconds
        self.pending = {}
        self.turns = {}

    async def current(self, route):
        return await self.bindings.resolve(route.sender, route.group, route.topic) == route

    async def approval(self, route):
        if not await self.current(route):
            return False
        loop = asyncio.get_running_loop()
        nonce = secrets.token_urlsafe(18)
        p = Pending(route, loop.create_future(), loop.time() + self.approval_seconds)
        self.pending[nonce] = p
        try:
            p.message_id = await self.bot.send(route.group, route.topic,
                f"[{route.market.upper()} Swing] Run one paid force preview (unpublished)? No publication or trade.",
                [{"text": label, "callback_data": f"tg1:{choice}:{nonce}"} for label, choice in (("Approve once", "y"), ("Deny", "n"))])
            async with asyncio.timeout_at(p.deadline):
                yes = await p.future
            return yes and await self.current(route)
        except TimeoutError:
            return False
        finally:
            self.pending.pop(nonce, None)

    async def callback(self, incoming):
        _, choice, nonce = incoming.text.split(":")
        pending = self.pending.get(nonce)
        if not pending or pending.future.done() or pending.message_id != incoming.message_id:
            return
        route = pending.route
        if (route.sender, route.group, route.topic) != (incoming.sender, incoming.group, incoming.topic):
            return
        if (asyncio.get_running_loop().time() >= pending.deadline or not await self.current(route)
                or pending.future.done() or self.pending.get(nonce) is not pending):
            return
        pending.future.set_result(choice == "y")
        try:
            await self.bot.answer(incoming.callback_id)
        except BotFailure:
            LOG.warning("Telegram callback acknowledgement failed")

    async def turn(self, route, incoming):
        asked = False

        async def consent():
            nonlocal asked
            if incoming.command != "preview" or asked:
                return False
            asked = True
            return await self.approval(route)

        try:
            # Only the owner's normalized question is sent, never whole Telegram updates,
            # quoted messages, callback identifiers, bot credentials or binding challenges.
            prompt = {
                "status": f"Show the live {route.market.upper()} Swing watchlist status. Do not force.",
                "preview": f"Force the {route.market.upper()} watchlist preview now and show the unpublished list.",
                "ask": incoming.text,
            }[incoming.command]
            if not await self.current(route):
                return
            try:
                result = await self.gateway.run(route.market, incoming.command, prompt, route.session(), consent)
            except GatewayError:
                result = "The restricted Claw agent could not complete this request. No automatic retry."
            if await self.current(route):
                await self.bot.send(route.group, route.topic, f"[{route.market.upper()} Swing] {result}")
        except (ControlApiError, SettingsError, BotFailure, OSError, TimeoutError):
            # Gateway/HTTP exceptions can contain raw prompts, bearer headers or bot URLs.
            LOG.error("Telegram agent turn failed; not retrying")
            # Never repeat a possibly delivered message. An actionable status is available in service logs.
        finally:
            self.turns.pop(route.session(), None)

    async def intake(self, update):
        if not isinstance(update, dict) or not self.progress.take(update.get("update_id")):
            return
        incoming = parse(update, self.bot.id, self.username)
        if incoming is None or not self.bindings.permits(incoming):
            return
        # Fence other hosts/restarts before any irreversible action, including consent.
        if not await self.bindings.heartbeat():
            raise BotFailure("listener lease or credential changed")
        if incoming.command == "callback":
            await self.callback(incoming)
            return
        if incoming.command in ("link", "bind"):
            if not self.progress.allow_turn("proof:" + incoming.command, 1):
                return
            try:
                await self.bindings.link(incoming)
            except ControlApiError as error:
                if error.status not in (400, 403, 404, 409, 410):
                    raise
                LOG.info("Telegram binding proof declined")
            return
        route = await self.bindings.resolve(incoming.sender, incoming.group, incoming.topic)
        if not route or route.bot_id != self.bot.id or (
                route.sender, route.group, route.topic) != (incoming.sender, incoming.group, incoming.topic):
            return
        key = route.session()
        if key in self.turns or len(self.turns) >= 2 or not self.progress.allow_turn(key, 2):
            LOG.info("Telegram busy or rate-limited turn ignored")
            if self.progress.allow_turn("busy:" + key, 15) and await self.current(route):
                await self.bot.send(route.group, route.topic, "This topic is busy. Please wait, then ask again.")
            return
        task = asyncio.create_task(self.turn(route, incoming))
        self.turns[key] = task
        # Consume unexpected task failures without letting asyncio log an upstream
        # exception/repr, either of which could include a Telegram token or chat content.
        task.add_done_callback(self.turn_finished)

    @staticmethod
    def turn_finished(task):
        if not task.cancelled() and task.exception() is not None:
            LOG.error("Telegram agent turn terminated unexpectedly")

    async def poll(self):
        while True:
            if not await self.bindings.heartbeat():
                raise BotFailure("listener lease or credential changed")
            batch = await self.bot.poll(self.progress.offset())
            for update in batch:
                await self.intake(update)

    async def stop(self):
        tasks = list(self.turns.values())
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)


async def deliver(bot, bindings):
    """Claim is reclaimable; begin atomically rechecks route/version and marks sending.
    Never repeat a send after an ambiguous response, crash, or lost acknowledgement."""
    claim = await bindings.claim()
    if claim is None:
        return False
    delivery = await bindings.begin(claim)
    if delivery is None:
        return True
    retry = None
    if delivery.bot_version != bindings.bot_version:
        outcome = "failed"
    else:
        try:
            current = await bindings.destination_current(delivery)
        except (ControlApiError, SettingsError, BotFailure, OSError, TimeoutError):
            # Nothing has been sent yet. Backend bounds retries and rechecks binding on begin.
            outcome, retry = "retry", 30
        else:
            if not current:
                await bindings.ack(claim, "failed", None)
                return True
            try:
                if delivery.entities:
                    await bot.send(delivery.chat_id, delivery.message_thread_id, delivery.text, entities=delivery.entities)
                else:
                    await bot.send(delivery.chat_id, delivery.message_thread_id, delivery.text)
                outcome = "sent"
            except BotFailure as error:
                if error.kind == "rate limited":
                    outcome, retry = "retry", error.retry_after
                elif error.kind == "rejected":
                    outcome = "failed"
                else:
                    outcome = "uncertain"
    await bindings.ack(claim, outcome, retry)
    return True
