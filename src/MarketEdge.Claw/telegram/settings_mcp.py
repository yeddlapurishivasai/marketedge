"""Consult only the portfolio-scoped, read-only settings MCP (never a generic paired chat)."""
import asyncio
import json
import os
from pathlib import Path
from uuid import UUID


class SettingsError(RuntimeError):
    pass


class SettingsMcp:
    def __init__(self, binary, api_base, ports):
        executable = Path(binary)
        if not executable.is_absolute() or not executable.is_file() or executable.is_symlink():
            raise SettingsError("Expected an installed absolute MarketEdge MCP executable")
        self.exe = str(executable)
        self.markets = {}
        self.portfolios = {}
        for market, conf in ports.items():
            if market not in ("india", "us"):
                raise SettingsError("Invalid MCP market")
            portfolio = str(UUID(conf["portfolioId"]))
            if UUID(portfolio).int == 0 or portfolio in self.portfolios.values():
                raise SettingsError("Invalid MCP portfolio")
            self.portfolios[market] = portfolio
            child = {k: os.environ[k] for k in ("SYSTEMROOT", "WINDIR", "TMP", "TEMP") if k in os.environ}
            params = {"PORTFOLIO_ID": portfolio, "MARKET": market, "API_BASE": api_base,
                      "API_APP_ID": conf["apiAppId"], "PLAN_AUTH": conf["auth"], "PLAN_CLIENT_ID": conf["clientId"]}
            if conf["auth"] == "client-secret":
                params.update({"TENANT_ID": conf["tenantId"], "PLAN_CLIENT_SECRET": conf["clientSecret"]})
            elif conf["auth"] != "managed-identity":
                raise SettingsError("Invalid planner credential mode")
            child.update({"MARKETEDGE_PAPER_" + k: v for k, v in params.items()})
            self.markets[market] = child

    async def matches(self, route):
        if self.portfolios.get(route.market) != route.portfolio:
            return False
        return await self.read(route.market) == {
            "portfolioId": route.portfolio, "market": route.market, "agentAlias": route.market + "_swing",
            "enabled": True, "revision": route.version, "chatId": route.group, "topicId": route.topic}

    async def read(self, market):
        proc = await asyncio.create_subprocess_exec(self.exe, "paper-telegram-settings-mcp", env=self.markets[market],
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL, limit=16384)

        async def send(frame):
            proc.stdin.write(json.dumps({"jsonrpc": "2.0", **frame}).encode() + b"\n")
            await proc.stdin.drain()
            if "id" not in frame:
                return
            result = json.loads(await proc.stdout.readline())
            if result.get("id") != frame["id"] or "error" in result or result.get("jsonrpc") != "2.0":
                raise SettingsError("Unexpected settings MCP reply")
            return result["result"]

        try:
            async with asyncio.timeout(30):
                initialized = await send({"id": 1, "method": "initialize", "params": {
                    "protocolVersion": "2025-11-25", "capabilities": {},
                    "clientInfo": {"name": "local-telegram-transport", "version": "1"}}})
                if "tools" not in initialized["capabilities"]:
                    raise SettingsError("Missing scoped settings MCP")
                await send({"method": "notifications/initialized"})
                listed = await send({"id": 2, "method": "tools/list", "params": {}})
                if [t["name"] for t in listed["tools"]] != ["telegram_get_settings"] or listed.get("nextCursor"):
                    raise SettingsError("Unexpected settings MCP inventory")
                result = await send({"id": 3, "method": "tools/call",
                                     "params": {"name": "telegram_get_settings", "arguments": {}}})
                route = result.get("structuredContent")
                if (result.get("isError") is True or not isinstance(route, dict)
                        or route.keys() != {"portfolioId", "market", "agentAlias", "enabled", "revision", "chatId", "topicId"}
                        or (route["market"], route["portfolioId"], route["agentAlias"])
                           != (market, self.portfolios[market], market + "_swing")
                        or type(route["enabled"]) is not bool or type(route["revision"]) is not int):
                    raise SettingsError("Could not verify the current portfolio route")
                return route
        except (KeyError, TypeError, ValueError, OSError, TimeoutError):
            raise SettingsError("Could not verify the current portfolio route") from None
        finally:
            if proc.returncode is None:
                try:
                    proc.kill()
                except ProcessLookupError:
                    pass
            await proc.wait()
