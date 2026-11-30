"""Restricted ZeroClaw v0.9.0 paired chat client for the Telegram transport."""

import asyncio
import hashlib
import hmac
import http.client
import json
import logging
import os
import re
import sys
import uuid
from collections.abc import Awaitable, Callable
from datetime import date
from urllib.parse import urlencode

from websockets.asyncio.client import connect


_PREFIX = "MARKETEDGE_TELEGRAM_GATEWAY_"
_MARKETS = frozenset(("india", "us"))
_READ = "paper_get_context"
_PREVIEW = "paper_force_watchlist_preview"
_MARKET_ENV = "MARKETEDGE_PAPER_MARKET"
_PORTFOLIO_ENV = "MARKETEDGE_PAPER_PORTFOLIO_ID"
_MASKED = "***MASKED***"
_PLANNER_ENV = frozenset({
    "MARKETEDGE_PAPER_API_BASE", "MARKETEDGE_PAPER_API_APP_ID", "MARKETEDGE_PAPER_TENANT_ID",
    "MARKETEDGE_PAPER_PLAN_AUTH", "MARKETEDGE_PAPER_PLAN_CLIENT_ID", "MARKETEDGE_PAPER_PLAN_CLIENT_SECRET",
})
_PREVIEW_ENV = frozenset({
    "MARKETEDGE_FOUNDRY_MODEL", "MARKETEDGE_FOUNDRY_ENDPOINT", "MARKETEDGE_FOUNDRY_API_KEY",
})
_LIMIT = 1_048_576
_TURN_SECONDS = 180
_QUIET = logging.Logger("telegram.gateway.wire", logging.CRITICAL + 1)


class GatewayError(RuntimeError):
    """A safe, fixed diagnostic suitable for the transport to report."""


class _NoRedirect(connect):
    def process_redirect(self, exc):
        return exc


def _unique_pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def _json(raw):
    return json.loads(raw, object_pairs_hook=_unique_pairs)


def config_fingerprint(config: dict) -> str:
    """Fingerprint a reviewed effective API config, excluding pairing-token rotation."""
    data = {**config, "gateway": dict(config["gateway"])}
    data["gateway"].pop("paired_tokens", None)
    canonical = json.dumps(data, sort_keys=True, separators=(",", ":"), allow_nan=False)
    return hashlib.sha256(canonical.encode()).hexdigest()


def _alias(market, role):
    return f"telegram_{market}_{role}"


def _bundle(market, role):
    return f"telegram_{market}_{role}_paper"


def _tool(market, role, name):
    return f"{_bundle(market, role)}__{name}"


def _require(condition):
    if not condition:
        raise GatewayError("Restricted gateway authorities did not match provisioning.")


def _validate(config, agents, inventory, markets, port, portfolios):
    gateway = config["gateway"]
    _require(config["schema_version"] == 4 and gateway["host"] == "127.0.0.1"
             and gateway["port"] == port and gateway["require_pairing"] is True
             and gateway["allow_public_bind"] is False
             and gateway["allow_remote_admin"] is False
             and gateway["trust_forwarded_headers"] is False
             and gateway["allow_self_upgrade"] is False
             and gateway["path_prefix"] is None and gateway["tls"] is None)
    _require(config["scheduler"]["enabled"] is False
             and config["pipeline"]["enabled"] is False
             and config["tools"]["optional"] == ["*"]
             and config["skills"]["allow_scripts"] is False
             and config["skills"]["open_skills_enabled"] is False)

    aliases = {_alias(market, role) for market in markets for role in ("read", "preview")}
    bundles = {_bundle(market, role) for market in markets for role in ("read", "preview")}
    _require(config["agents"].keys() == aliases and config["risk_profiles"].keys() == aliases
             and config["mcp_bundles"].keys() == bundles)
    effective = agents["agents"]
    _require(len(effective) == len(aliases)
             and {agent["alias"] for agent in effective if agent["enabled"] is True} == aliases)

    servers = config["mcp"]["servers"]
    _require(config["mcp"]["enabled"] is True and config["mcp"]["deferred_loading"] is False
             and len(servers) == len(bundles) and {server["name"] for server in servers} == bundles)
    for server in servers:
        _require(server["transport"] == "stdio" and bool(server["command"])
                 and server["url"] is None and server["headers"] == {}
                 and server["pinned_resources"] == [])

    for market in markets:
        for role in ("read", "preview"):
            bundle = _bundle(market, role)
            _require(config["mcp_bundles"][bundle] == {"servers": [bundle], "exclude": []})
            server = next(server for server in servers if server["name"] == bundle)
            bound_market, bound_role, bound_portfolio = server["args"][-3:]
            _require((bound_market, bound_role) == (market, role)
                     and bound_portfolio == portfolios[market])
            env = server["env"]
            allowed_env = {_MARKET_ENV, _PORTFOLIO_ENV} | _PLANNER_ENV
            if role == "preview":
                allowed_env |= _PREVIEW_ENV
            _require(env.keys() <= allowed_env
                     and env.get(_MARKET_ENV) in (market, _MASKED)
                     and env.get(_PORTFOLIO_ENV) in (bound_portfolio, _MASKED))
            _validate_agent(config, market, role)
            actual = inventory(_alias(market, role))["tools"]
            names = (_READ,) if role == "read" else (_READ, _PREVIEW)
            expected = {_tool(market, role, name): name for name in names}
            _require(len(actual) == len(expected)
                     and {tool["name"] for tool in actual} == expected.keys())
            for tool in actual:
                _require(tool["parameters"] == _tool_schema(expected[tool["name"]]))


def _tool_schema(name):
    schema = {"type": "object", "additionalProperties": False}
    if name == _PREVIEW:
        schema.update(properties={"mode": {"type": "string", "const": "force"}}, required=["mode"])
    else:
        schema.update(
            properties={
                "mode": {"type": "string", "enum": ["manual", "scheduled"]},
                "expectedSession": {
                    "type": "string", "format": "date",
                    "description": "Compare-only intended completed exchange session, scheduled mode only.",
                },
            },
            oneOf=[
                {"properties": {"mode": {"const": "manual"}}, "not": {"required": ["expectedSession"]}},
                {"properties": {"mode": {"const": "scheduled"}}, "required": ["mode", "expectedSession"]},
            ],
        )
    return schema


def _validate_agent(config, market, role):
    alias = _alias(market, role)
    agent = config["agents"][alias]
    profile = config["risk_profiles"][alias]
    _require(agent["enabled"] is True and agent["risk_profile"] == alias
             and agent["mcp_bundles"] == [_bundle(market, role)]
             and agent["channels"] == [] and agent["cron_jobs"] == []
             and agent["delegates"] == [] and agent["delegate_same_risk_profile"] is False
             and agent["acp_enable_mcp"] is False and agent["a2a"]["published"] is False
             and agent["workspace"]["access"] == {}
             and agent["workspace"]["unrestricted_filesystem"] is False
             and agent["workspace"]["read_memory_from"] == [])
    read = [_tool(market, role, _READ)]
    ask = [] if role == "read" else [_tool(market, role, _PREVIEW)]
    _require(profile["level"] == "supervised" and profile["allowed_tools"] == read + ask
             and profile["auto_approve"] == read and profile["always_ask"] == ask
             and profile["excluded_tools"] == [] and profile["workspace_only"] is True
             and profile["allowed_commands"] == [] and profile["allowed_roots"] == []
             and profile["shell_env_passthrough"] == []
             and profile.get("approval_route") is None
             and profile["delegation_policy"] == {"mode": "forbidden"})


def _revision(status):
    app = status["application"]
    revision = app["published_revision"]
    _require(status["pending_reload"] is False and app["truncated"] is False
             and isinstance(revision["epoch"], str) and type(revision["sequence"]) is int)
    for record in app["records"]:
        _require(record["outcome"] != "queued_for_reload"
                 or record["path"] == ["gateway", "paired_tokens"])
    return revision


def _uuid(value):
    try:
        parsed = uuid.UUID(value)
        return parsed.int != 0 and str(parsed) == value
    except (ValueError, AttributeError, TypeError):
        return False


def _check_child_binding(market, role, portfolio):
    if market not in _MARKETS or role not in ("read", "preview") or not _uuid(portfolio):
        raise GatewayError("Invalid restricted MCP child binding.")
    if os.environ.get(_MARKET_ENV) != market or os.environ.get(_PORTFOLIO_ENV) != portfolio:
        raise GatewayError("Restricted MCP child environment does not match its binding.")


def _launch_child(executable, market, role, portfolio):
    _check_child_binding(market, role, portfolio)
    if not os.path.isabs(executable):
        raise GatewayError("Restricted MCP child executable must use an absolute path.")
    allowed = _PLANNER_ENV | {"SYSTEMROOT", "WINDIR", "TEMP", "TMP", "LANG", "LC_ALL"}
    if role == "preview":
        allowed |= _PREVIEW_ENV
    env = {key: value for key, value in os.environ.items() if key in allowed}
    env.update(MARKETEDGE_PAPER_MARKET=market, MARKETEDGE_PAPER_PORTFOLIO_ID=portfolio,
               MARKETEDGE_PAPER_CHAT_PREVIEW="1" if role == "preview" else "0")
    os.execve(executable, [executable, "paper-mcp"], env)


def _render_evidence(intent, output, market, portfolio):
    failure = GatewayError("Restricted gateway returned invalid tool evidence.")
    try:
        value = _json(output)
        if not isinstance(value, dict) or value.get("portfolioId") != portfolio:
            raise failure
        target = value["targetSession"]
        if date.fromisoformat(target).isoformat() != target:
            raise failure
        if intent == "status":
            if value.get("market") != market:
                raise failure
            if value.get("status") == "notPrepared" and "acceptedPlan" not in value:
                return f"No accepted watchlist for {target}."
            receipt = value["acceptedPlan"]
            tickers = receipt["tickers"]
            if (value.get("status") != "prepared" or receipt.get("targetSession") != target
                    or not isinstance(tickers, list) or type(receipt.get("count")) is not int
                    or receipt["count"] != len(tickers)):
                raise failure
            label = "Accepted watchlist"
        else:
            rows = value["proposedWatchlist"]
            if value.get("status") != "preview" or value.get("published") is not False or not isinstance(rows, list):
                raise failure
            tickers = [row["ticker"] for row in rows]
            label = "Unpublished preview"
        if not all(isinstance(ticker, str) and re.fullmatch(r"[A-Z0-9.&-]{1,30}", ticker)
                   for ticker in tickers) or len(tickers) != len(set(tickers)):
            raise failure
        return f"{label} for {target}: {', '.join(tickers) if tickers else 'no tickers'}."
    except (AttributeError, KeyError, TypeError, ValueError):
        raise failure from None


class Gateway:
    def __init__(self, port: int, token: str, fingerprint: str, markets: frozenset[str],
                 expected_portfolios: dict[str, str]):
        if (type(port) is not int or not 1 <= port <= 65535
                or not re.fullmatch(r"[A-Za-z0-9._~-]{16,512}", token)
                or not re.fullmatch(r"[a-f0-9]{64}", fingerprint)
                or not markets or not markets <= _MARKETS
                or expected_portfolios.keys() != markets
                or not all(_uuid(value) for value in expected_portfolios.values())
                or len(set(expected_portfolios.values())) != len(markets)):
            raise GatewayError("Restricted gateway settings are missing or invalid.")
        self._port = port
        self._token = token
        self._fingerprint = fingerprint
        self._markets = markets
        self._portfolios = dict(expected_portfolios)

    @classmethod
    async def from_env(cls, expected_portfolios: dict[str, str]):
        try:
            gateway = cls(
                int(os.environ[_PREFIX + "PORT"]), os.environ[_PREFIX + "TOKEN"],
                os.environ[_PREFIX + "CONFIG_SHA256"], frozenset(os.environ[_PREFIX + "MARKETS"].split(",")),
                expected_portfolios,
            )
        except (KeyError, ValueError):
            raise GatewayError("Restricted gateway settings are missing or invalid.") from None
        await gateway._verify()
        return gateway

    def _get(self, path):
        # http.client follows neither redirects nor environment proxy settings.
        conn = http.client.HTTPConnection("127.0.0.1", self._port, timeout=4)
        try:
            conn.request("GET", path, headers={"Authorization": "Bearer " + self._token})
            with conn.getresponse() as response:
                _require(response.status == 200)
                raw = response.read(_LIMIT + 1)
                _require(len(raw) <= _LIMIT)
                return _json(raw)
        finally:
            conn.close()

    def _attest(self):
        first = _revision(self._get("/api/config/reload-status"))
        _require(self._get("/api/config/drift") == {"drifted": []})
        config = self._get("/api/config")
        _require(hmac.compare_digest(config_fingerprint(config), self._fingerprint))
        _validate(config, self._get("/api/agents/available"),
                  lambda alias: self._get("/api/tools?" + urlencode({"agent": alias})),
                  self._markets, self._port, self._portfolios)
        _require(first == _revision(self._get("/api/config/reload-status")))

    async def _verify(self):
        try:
            await asyncio.wait_for(asyncio.to_thread(self._attest), 12)
        except GatewayError:
            raise
        except Exception:
            raise GatewayError("Restricted gateway verification failed.") from None

    async def run(self, market: str, intent: str, prompt: str, session_key: str,
                  approval: Callable[[], Awaitable[bool]]) -> str:
        if (market not in self._markets or intent not in ("status", "ask", "preview")
                or not isinstance(prompt, str) or not prompt.strip() or len(prompt) > 16000
                or not isinstance(session_key, str) or not 1 <= len(session_key) <= 256):
            raise GatewayError("Invalid restricted gateway request.")
        role = "preview" if intent == "preview" else "read"
        alias = _alias(market, role)
        # A paid preview never shares conversation history or reuses its approval.
        thread = uuid.uuid4() if role == "preview" else uuid.UUID(
            bytes=hashlib.sha256((alias + "\0" + session_key).encode()).digest()[:16], version=5)
        query = urlencode({"agent": alias, "session_id": str(thread)})
        try:
            async with asyncio.timeout(_TURN_SECONDS):
                await self._verify()
                async with _NoRedirect(
                    f"ws://127.0.0.1:{self._port}/ws/chat?{query}",
                    subprotocols=["zeroclaw.v1", "bearer." + self._token], proxy=None,
                    open_timeout=5, close_timeout=2, max_size=_LIMIT, logger=_QUIET,
                ) as ws:
                    if ws.subprotocol != "zeroclaw.v1":
                        raise GatewayError("Restricted gateway chat protocol was not negotiated.")
                    return await self._turn(ws, market, intent, prompt, approval)
        except GatewayError:
            raise
        except Exception:
            raise GatewayError("Restricted gateway turn failed or timed out.") from None

    async def _turn(self, ws, market, intent, prompt, approval):
        role = "preview" if intent == "preview" else "read"
        read, preview = (_tool(market, role, name) for name in (_READ, _PREVIEW))
        target = preview if intent == "preview" else read
        await ws.send(json.dumps({"type": "message", "content": prompt}))
        asked = False
        content = ""
        pending = {}
        seen_ids = set()
        seen_tools = set()
        answer = None
        for _ in range(4096):
            event = _json(await ws.recv())
            kind = event["type"]
            if kind == "approval_request":
                rid = event.get("request_id")
                ttl = event.get("timeout_secs")
                if (role != "preview" or asked or event.get("tool") != _tool(market, role, _PREVIEW)
                        or event.get("arguments_summary") != "mode: force"
                        or not isinstance(rid, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", rid)
                        or type(ttl) is not int or not 0 < ttl <= 120):
                    raise GatewayError("Unexpected restricted gateway approval request.")
                asked = True
                try:
                    async with asyncio.timeout(ttl):
                        approved = await approval() is True
                except TimeoutError:
                    approved = False
                await ws.send(json.dumps({"type": "approval_response", "request_id": rid,
                                          "decision": "approve" if approved else "deny"}))
                if not approved:
                    return "Unpublished preview was not approved."
            elif kind in ("tool_call", "tool_result") and intent != "ask":
                name, call_id = event.get("name"), event.get("id")
                if (not isinstance(call_id, str) or not call_id
                        or (name != read and not (name == preview and asked))):
                    raise GatewayError("Unexpected restricted gateway tool evidence.")
                if kind == "tool_call":
                    args = event.get("args")
                    valid_args = args == {"mode": "force"} if name == preview else args in ({}, {"mode": "manual"})
                    if not valid_args or name in seen_tools or call_id in seen_ids:
                        raise GatewayError("Unexpected restricted gateway tool call.")
                    seen_tools.add(name)
                    seen_ids.add(call_id)
                    pending[call_id] = name
                else:
                    if pending.pop(call_id, None) != name or event.get("isError") is True:
                        raise GatewayError("Unmatched or failed restricted gateway tool result.")
                    evidence = _render_evidence("status" if name == read else "preview", event.get("output"),
                                                market, self._portfolios[market])
                    if name == target:
                        answer = evidence
            elif kind in ("done", "message"):
                if intent != "ask":
                    if answer is None or pending:
                        raise GatewayError("Restricted gateway did not return fresh tool evidence.")
                    return answer
                answer = event.get("content") or content
                if not isinstance(answer, str) or not answer.strip() or len(answer) > 65536:
                    raise GatewayError("Restricted gateway returned no usable answer.")
                return answer.replace(self._token, "[redacted]")
            elif kind == "chunk" and intent == "ask":
                content += event["content"]
                if len(content) > 65536:
                    raise GatewayError("Restricted gateway answer exceeded its limit.")
            elif kind == "chunk_reset":
                content = ""
            elif kind == "error":
                raise GatewayError("Restricted gateway reported a turn failure.")
            # Other frames (e.g. tool/usage progress) cannot authorize anything.
        raise GatewayError("Restricted gateway sent too many frames.")


if __name__ == "__main__":
    try:
        if len(sys.argv) == 6 and sys.argv[1] == "launch-child":
            _launch_child(*sys.argv[2:])
        elif len(sys.argv) == 1:
            # Never fetch and trust-on-first-use. Input is a separately reviewed effective config.
            raw = sys.stdin.buffer.read(_LIMIT + 1)
            if len(raw) > _LIMIT:
                raise ValueError
            print(config_fingerprint(_json(raw)))
        else:
            raise ValueError
    except Exception:
        raise SystemExit("Restricted gateway provisioning failed.") from None
