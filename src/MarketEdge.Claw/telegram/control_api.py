"""Workload-only MarketEdge calls for the local Telegram transport."""

from __future__ import annotations

import http.client
import ipaddress
import json
import re
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from collections.abc import Mapping
from dataclasses import dataclass, field
from bot import message_entities

_MARKETS = frozenset({"india", "us"})
_BEARER = re.compile(r"[A-Za-z0-9._~+/-]+=*")
_CHALLENGE = re.compile(r"[A-Fa-f0-9]{40}")
_COMMANDS = frozenset({"ask", "status", "preview", "callback"})
_MAX_RESPONSE = 128 * 1024
_TIMEOUT = 8.0


class ControlApiError(Exception):
    """Sanitized failure. An ambiguous write must be reconciled, not blindly retried."""

    def __init__(
        self, operation: str, reason: str, *, status: int | None = None,
        ambiguous: bool = False, retry_after: int | None = None,
    ) -> None:
        self.operation = operation
        self.reason = reason
        self.status = status
        self.ambiguous = ambiguous
        self.retry_after = retry_after
        super().__init__(f"{operation}: {reason}" + (f" (HTTP {status})" if status else ""))


def _uuid(value: object) -> str:
    if not isinstance(value, (str, uuid.UUID)):
        raise ValueError("invalid UUID")
    try:
        parsed = uuid.UUID(str(value))
    except ValueError:
        raise ValueError("invalid UUID") from None
    if not parsed.int or not isinstance(value, uuid.UUID) and str(parsed) != value.lower():
        raise ValueError("invalid UUID")
    return str(parsed)


def _origin(value: str) -> str:
    try:
        url = urllib.parse.urlsplit(value)
        host = url.hostname
        port = url.port
        if host is None or any(ord(char) <= 32 for char in value):
            raise ValueError()
        try:
            loopback = ipaddress.ip_address(host).is_loopback
        except ValueError:
            loopback = host == "localhost"
        if (
            (url.scheme != "https" and not (url.scheme == "http" and loopback))
            or url.username is not None or url.password is not None
            or url.path not in ("", "/") or "?" in value or "#" in value
            or "\\" in value or "%" in host or port == 0
            or not re.fullmatch(r"[a-z0-9.:-]+", host)
        ):
            raise ValueError()
    except (AttributeError, TypeError, ValueError):
        raise ValueError("MarketEdge control API requires a fixed HTTPS or loopback origin") from None
    return f"{url.scheme}://{url.netloc}"


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def _retry_after(headers) -> int | None:
    value = headers.get("Retry-After", "")
    return int(value) if re.fullmatch(r"[0-9]{1,9}", value) else None


def _unique_pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def _invalid_constant(_):
    raise ValueError("invalid JSON value")


class _Http:
    def __init__(self) -> None:
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _NoRedirect())

    def json(
        self, operation: str, url: str, *, body: bytes | None = None,
        headers: Mapping[str, str] | None = None, mutation: bool = False,
    ):
        request = urllib.request.Request(
            url, data=body, headers={"Accept": "application/json", **(headers or {})},
            method="POST" if body is not None else "GET",
        )
        try:
            with self._opener.open(request, timeout=_TIMEOUT) as response:
                status = response.status
                data = response.read(_MAX_RESPONSE + 1)
        except urllib.error.HTTPError as error:
            status = error.code
            retry_after = _retry_after(error.headers)
            error.close()
            raise ControlApiError(
                operation, "request rejected", status=status,
                ambiguous=mutation and status >= 500, retry_after=retry_after,
            ) from None
        except (OSError, http.client.HTTPException):
            raise ControlApiError(operation, "transport failure", ambiguous=mutation) from None
        if status == 204 and not data:
            return None
        if len(data) > _MAX_RESPONSE or not data:
            raise ControlApiError(operation, "invalid response", ambiguous=mutation)
        try:
            return json.loads(
                data.decode("utf-8"), object_pairs_hook=_unique_pairs,
                parse_constant=_invalid_constant,
            )
        except (ValueError, RecursionError):
            raise ControlApiError(operation, "invalid response", ambiguous=mutation) from None


@dataclass(frozen=True)
class EntraCredential:
    """A dedicated Telegram workload principal; audience cannot be supplied by a caller."""

    tenant_id: str
    client_id: str
    api_app_id: str
    client_secret: str = field(repr=False)

    def __post_init__(self) -> None:
        for name in ("tenant_id", "client_id", "api_app_id"):
            object.__setattr__(self, name, _uuid(getattr(self, name)))
        if not isinstance(self.client_secret, str) or not 1 <= len(self.client_secret) <= 4096:
            raise ValueError("invalid Entra client secret")


class _Token:
    def __init__(self, credential: EntraCredential, http: _Http) -> None:
        self._credential = credential
        self._http = http
        self._lock = threading.Lock()
        self._cached: tuple[str, float] | None = None

    def get(self) -> str:
        with self._lock:
            if self._cached is not None and time.monotonic() < self._cached[1]:
                return self._cached[0]
            config = self._credential
            started = time.monotonic()
            value = self._http.json(
                "access token",
                f"https://login.microsoftonline.com/{config.tenant_id}/oauth2/v2.0/token",
                body=urllib.parse.urlencode({
                    "grant_type": "client_credentials",
                    "client_id": config.client_id,
                    "client_secret": config.client_secret,
                    "scope": f"api://{config.api_app_id}/.default",
                }).encode("ascii"),
                headers={"Content-Type": "application/x-www-form-urlencoded"},
            )
            if not isinstance(value, dict):
                raise ControlApiError("access token", "invalid response")
            token = value.get("access_token")
            kind = value.get("token_type")
            lifetime = value.get("expires_in")
            if isinstance(lifetime, str) and re.fullmatch(r"[0-9]{1,9}", lifetime):
                lifetime = int(lifetime)
            if (
                not isinstance(token, str) or len(token) > 16000 or not _BEARER.fullmatch(token)
                or not isinstance(kind, str) or kind.lower() != "bearer"
                or type(lifetime) is not int or lifetime <= 0
            ):
                raise ControlApiError("access token", "invalid response")
            self._cached = (token, started + max(0, min(lifetime, 3600) - 60))
            return token

    def invalidate(self, token: str) -> None:
        with self._lock:
            if self._cached is not None and self._cached[0] == token:
                self._cached = None


@dataclass(frozen=True)
class DeliveryClaim:
    bot_version: int
    delivery_id: str
    lease_id: str


@dataclass(frozen=True)
class Delivery:
    chat_id: int
    message_thread_id: int
    text: str = field(repr=False)
    bot_version: int
    portfolio_id: str
    route_version: int
    entities: tuple[dict, ...] = field(default=(), repr=False)


@dataclass(frozen=True)
class Binding:
    portfolio_id: str
    market: str
    chat_id: int
    topic_id: int
    revision: int


@dataclass(frozen=True)
class AdapterHeartbeat:
    bot_id: int
    bot_version: int
    next_offset: int
    linked_sender_id: int | None
    routes: tuple[Binding, ...]


@dataclass(frozen=True)
class AdapterSession(AdapterHeartbeat):
    token: str = field(repr=False)


def _integer(value: object, minimum: int, maximum: int) -> int:
    if type(value) is not int or not minimum <= value <= maximum:
        raise ValueError("invalid numeric identifier")
    return value


def _positive_id(value: object) -> int:
    return _integer(value, 1, (1 << 52) - 1)


def _chat_id(value: object) -> int:
    return _integer(value, -((1 << 52) - 1), -1)


def _thread_id(value: object) -> int:
    return _integer(value, 2, (1 << 31) - 1)


def _version(value: object) -> int:
    return _integer(value, 1, (1 << 31) - 1)


def _offset(value: object) -> int:
    return _integer(value, 0, 1 << 31)


def _wire_id(value: object, validator) -> int:
    if not isinstance(value, str) or not re.fullmatch(r"-?[1-9][0-9]{0,15}", value):
        raise ValueError("invalid wire identifier")
    return validator(int(value))


def _as_object(value: object) -> dict:
    if not isinstance(value, dict):
        raise ValueError("invalid object")
    return value


class ControlApi:
    """Local client pinned to one origin and explicit market-to-portfolio mappings."""

    def __init__(
        self, api_base: str, portfolios: Mapping[str, str], credential: EntraCredential,
        listener_id: str,
    ) -> None:
        self._http = _Http()
        self._token = _Token(credential, self._http)
        self._base = _origin(api_base)
        self._listener_id = _uuid(listener_id)
        if not portfolios or not set(portfolios) <= _MARKETS:
            raise ValueError("configure one portfolio per supported market")
        self._portfolios = {market: _uuid(value) for market, value in portfolios.items()}
        if len(set(self._portfolios.values())) != len(self._portfolios):
            raise ValueError("a portfolio cannot be shared between markets")

    @property
    def markets(self) -> tuple[str, ...]:
        return tuple(self._portfolios)

    def _portfolio(self, market: str) -> str:
        if market not in self._portfolios:
            raise ControlApiError("portfolio", "market is not configured")
        return self._portfolios[market]

    def _request(
        self, operation: str, endpoint: str, payload: dict,
    ):
        path = f"/api/telegram/transport/{endpoint}"
        body = json.dumps(
            {"listenerId": self._listener_id, **payload}, allow_nan=False, separators=(",", ":"),
        ).encode()
        token = self._token.get()
        headers = {"Authorization": f"Bearer {token}", "Content-Type": "application/json"}
        try:
            return self._http.json(operation, self._base + path, body=body, headers=headers, mutation=True)
        except ControlApiError as error:
            if error.status == 401:
                self._token.invalidate(token)
            raise

    def session(self) -> AdapterSession:
        value = self._request("adapter session", "session", {})
        try:
            value = _as_object(value)
            token = value["token"]
            state = self._state(value)
            if not isinstance(token, str) or not re.fullmatch(rf"{state.bot_id}:[A-Za-z0-9_-]{{20,128}}", token):
                raise ValueError()
            return AdapterSession(
                state.bot_id, state.bot_version, state.next_offset, state.linked_sender_id, state.routes, token,
            )
        except (KeyError, ValueError):
            raise ControlApiError("adapter session", "invalid response", ambiguous=True) from None

    def heartbeat(self, bot_version: int, offset: int | None = None) -> AdapterHeartbeat:
        payload = {"botVersion": _version(bot_version)}
        if offset is not None:
            payload["nextOffset"] = _offset(offset)
        reply = self._request("adapter heartbeat", "heartbeat", payload)
        try:
            value = _as_object(reply)
            if "token" in value:  # Credential readback is valid only on the session endpoint.
                raise ValueError()
            return self._state(value)
        except (KeyError, ValueError):
            raise ControlApiError("adapter heartbeat", "invalid response", ambiguous=True) from None

    def _state(self, value: dict) -> AdapterHeartbeat:
        active_version = _version(value["botVersion"])
        raw_routes = value["routes"]
        if not isinstance(raw_routes, list) or len(raw_routes) > 100:
            raise ValueError()
        routes = []
        seen_destinations = set()
        seen_markets = set()
        for raw in raw_routes:
            route = _as_object(raw)
            market = route["market"]
            portfolio = _uuid(route["portfolioId"])
            if (
                not isinstance(market, str) or self._portfolios.get(market) != portfolio
                or route["enabled"] is not True
                or _version(route["botVersion"]) != active_version
            ):
                continue
            destination = (
                _wire_id(route["chatId"], _chat_id), _thread_id(route["messageThreadId"]),
            )
            if market in seen_markets or destination in seen_destinations:
                raise ValueError()
            seen_markets.add(market)
            seen_destinations.add(destination)
            routes.append(Binding(portfolio, market, *destination, _version(route["routeVersion"])))
        sender = value["linkedSenderId"]
        return AdapterHeartbeat(
            _wire_id(value["botUserId"], _positive_id), active_version, _offset(value["nextOffset"]),
            None if sender is None else _wire_id(sender, _positive_id), tuple(routes),
        )

    def verify(
        self, bot_version: int, code: str, sender_id: int, chat_id: int, topic_id: int | None,
    ) -> None:
        """Attest IDs from validated Bot API intake under the active transport lease."""
        if not isinstance(code, str) or not _CHALLENGE.fullmatch(code):
            return
        sender = _positive_id(sender_id)
        if topic_id is None and _positive_id(chat_id) != sender:
            raise ValueError("linking requires a private chat")
        self._request("verify challenge", "verify", {
            "botVersion": _version(bot_version), "code": code, "senderId": str(sender),
            "chatId": str(chat_id if topic_id is None else _chat_id(chat_id)),
            "messageThreadId": None if topic_id is None else _thread_id(topic_id),
            "chatType": "private" if topic_id is None else "supergroup",
            "isForum": topic_id is not None,
        })

    def resolve(
        self, bot_version: int, sender_id: int, chat_id: int, topic_id: int, command: str,
    ) -> Binding | None:
        """Resolve only approved commands against fresh, locally permitted API bindings."""
        if not isinstance(command, str) or command not in _COMMANDS:
            return None
        sender = _positive_id(sender_id)
        destination = _chat_id(chat_id), _thread_id(topic_id)
        beat = self.heartbeat(bot_version)
        if beat.bot_version != bot_version or beat.linked_sender_id != sender:
            return None
        return next((row for row in beat.routes if (row.chat_id, row.topic_id) == destination), None)

    def claim_outbox(self, bot_version: int) -> DeliveryClaim | None:
        """Claim a lease only. It is not authority to send a message."""
        reply = self._request("outbox claim", "outbox/claim", {"botVersion": _version(bot_version)})
        if reply is None:
            return None
        try:
            value = _as_object(reply)
            return DeliveryClaim(bot_version, _uuid(value["deliveryId"]), _uuid(value["leaseId"]))
        except (KeyError, ValueError):
            raise ControlApiError("outbox claim", "invalid lease response", ambiguous=True) from None

    def begin_outbox(self, claim: DeliveryClaim) -> Delivery | None:
        """Ask the API to recheck the active binding and consume permission to send once."""
        reply = self._request(
            "outbox begin", f"outbox/{_uuid(claim.delivery_id)}/begin",
            {"botVersion": _version(claim.bot_version), "leaseId": _uuid(claim.lease_id)},
        )
        if reply is None:
            return None
        try:
            value = _as_object(reply)
            text = value["text"]
            if not isinstance(text, str) or not text.strip() or len(text) > 4096:
                raise ValueError()
            delivery = Delivery(
                _chat_id(value["chatId"]), _thread_id(value["messageThreadId"]), text,
                _version(value["botVersion"]), _uuid(value["portfolioId"]),
                _version(value["routeVersion"]),
                message_entities(text, value.get("entities") or []),
            )
        except (KeyError, ValueError):
            raise ControlApiError("outbox begin", "invalid delivery response", ambiguous=True) from None
        # Begin atomically validates the queued binding. Also require the current
        # destination to be present in *this listener's* local portfolio map.
        beat = self.heartbeat(claim.bot_version)
        if (
            beat.linked_sender_id is None or beat.bot_version != delivery.bot_version
            or claim.bot_version != delivery.bot_version
            or not any(
                (route.portfolio_id, route.revision, route.chat_id, route.topic_id)
                == (delivery.portfolio_id, delivery.route_version, delivery.chat_id, delivery.message_thread_id)
                for route in beat.routes
            )
        ):
            self.ack_outbox(claim, "failed")
            return None
        return delivery

    def ack_outbox(
        self, claim: DeliveryClaim, outcome: str, *, retry_after_seconds: int | None = None,
    ) -> None:
        """Record the result, replaying only the identical ACK once on an ambiguous reply."""
        if outcome not in ("sent", "retry", "failed", "uncertain"):
            raise ValueError("invalid delivery outcome")
        payload: dict = {
            "botVersion": _version(claim.bot_version), "leaseId": _uuid(claim.lease_id), "outcome": outcome,
        }
        if retry_after_seconds is not None:
            if outcome != "retry":
                raise ValueError("retry interval requires retry outcome")
            payload["retryAfterSeconds"] = _integer(retry_after_seconds, 0, 86400)
        endpoint = f"outbox/{_uuid(claim.delivery_id)}/ack"
        try:
            self._request("outbox ack", endpoint, payload)
        except ControlApiError as error:
            if not error.ambiguous or error.retry_after is not None:
                raise
            self._request("outbox ack", endpoint, payload)
