"""Render a new, credential-free v0.9 gateway config; never patch a running gateway.

Each market/ingress has its own gateway, data directory and MCP child. A tool name
in a model prompt is not a security boundary: configure the child catalog as well
as the gateway's non-CLI exclusions and approval policy.
"""
import argparse
import json
import tomllib
from pathlib import Path

MARKETS = ("india", "us")
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
PROFILES = ("status", "restricted-preview", "telegram", "scheduled", "paired-interactive")
READ = "paper_get_context"
FORCE = "paper_force_watchlist_preview"
PREPARE = "paper_prepare_watchlist"
ADD = "paper_approve_and_add"
PRIVILEGED = (PREPARE, ADD)
INTERACTIVE = "MARKETEDGE_PAPER_INTERACTIVE_WATCHLIST"
PREVIEW = "MARKETEDGE_PAPER_CHAT_PREVIEW"
SETTINGS = "telegram_get_settings"


def catalog(profile):
    if profile in ("status", "telegram", "scheduled"):
        return (READ,)
    if profile == "restricted-preview":
        return (READ, FORCE)
    if profile == "paired-interactive":
        return (READ, FORCE, PREPARE, ADD)
    raise ValueError("Unknown watchlist profile")


def render(market, profile, enable_interactive=False, include_settings=False):
    if market not in MARKETS or profile not in PROFILES:
        raise ValueError("Unknown market/profile")
    paired = profile == "paired-interactive"
    if paired != enable_interactive:
        raise ValueError("Paired interactive provisioning requires an explicit matching opt-in")
    if include_settings and not paired:
        raise ValueError("The route settings reader must be a separate opt-in paired child")
    server = f"marketedge_{market}_paper"
    alias = market + "_swing_" + profile.replace("-", "_")
    allowed = [server + "__" + name for name in catalog(profile)]
    # Keep status approval independent; every write/paid operation demands a
    # fresh browser approval even after a previous 'always allow' decision.
    asked = [t for t in allowed if t != server + "__" + READ]
    excluded = [server+"__"+t for t in (FORCE, *PRIVILEGED) if server+"__"+t not in allowed]
    read_tools = [server+"__"+READ]
    servers = [server]
    route = ""
    if include_settings:
        reader = f"marketedge_{market}_settings"
        servers.append(reader)
        read_tools.append(reader+"__"+SETTINGS)
        allowed.append(reader+"__"+SETTINGS)
        route = f'''[[mcp.servers]]
name = "{reader}"
transport = "stdio"
command = "/zeroclaw-data/.zeroclaw/shared/marketedge-swing-shadow"
args = ["paper-telegram-settings-mcp"]
tool_timeout_secs = 30
[mcp.servers.env]
MARKETEDGE_PAPER_MARKET = "{market}"
MARKETEDGE_PAPER_PORTFOLIO_ID = "{PORTFOLIOS[market]}"
'''
    port = {"status": 42631, "restricted-preview": 42633, "paired-interactive": 42635,
            "telegram": 42637, "scheduled": 42639}[profile] + MARKETS.index(market)
    optin = (f'{INTERACTIVE} = "1"\n' if paired else f'{PREVIEW} = "1"\n' if profile == "restricted-preview" else "")
    return f'''# Secret-free policy, not a credential-bearing or immediately runnable installation.
# Do not merge this file into an existing gateway or reuse a volume across profiles.
schema_version = 4
[providers.models.custom.marketedge_foundry]
model = "gpt-6-sol"
uri = "https://yeddlapurishivasai-6995-resource.services.ai.azure.com/openai/v1/responses"
wire_api = "responses"
[gateway]
host = "127.0.0.1"
port = {port}
require_pairing = true
allow_public_bind = false
allow_remote_admin = false
[scheduler]
enabled = false
catch_up_on_startup = false
[channels]
cli = false
[agents.default]
risk_profile = "no_tools"
mcp_bundles = []
[risk_profiles.no_tools]
level = "readonly"
deny_all_tools = true
[agents.{alias}]
risk_profile = "{alias}"
model_provider = "custom.marketedge_foundry"
mcp_bundles = ["{server}"]
skill_bundles = ["marketedge_{market}"]
channels = []
delegates = []
cron_jobs = []
[skill_bundles.marketedge_{market}]
directory = "/zeroclaw-data/.zeroclaw/shared/skills/marketedge_{market}"
[risk_profiles.{alias}]
level = "supervised"
allowed_tools = {json.dumps(allowed)}
always_ask = {json.dumps(asked)}
auto_approve = {json.dumps(read_tools)}
excluded_tools = {json.dumps(excluded)}
[mcp]
enabled = true
[[mcp.servers]]
name = "{server}"
transport = "stdio"
command = "/zeroclaw-data/.zeroclaw/shared/marketedge-swing-shadow"
args = [{json.dumps("paper-paired-mcp" if paired else "paper-mcp")}]
tool_timeout_secs = {420 if FORCE in catalog(profile) else 30}
[mcp.servers.env]
MARKETEDGE_PAPER_MARKET = "{market}"
MARKETEDGE_PAPER_PORTFOLIO_ID = "{PORTFOLIOS[market]}"
{optin}{route}[mcp_bundles.{server}]
servers = {json.dumps(servers)}
'''


def write_new(path, market, profile, enable_interactive, include_settings=False):
    text = render(market, profile, enable_interactive, include_settings)
    tomllib.loads(text)
    with path.open("x", encoding="utf-8", newline="\n") as out:
        out.write(text)


def main(argv=None):
    cmd = argparse.ArgumentParser(description=__doc__)
    cmd.add_argument("--market", choices=MARKETS, required=True)
    cmd.add_argument("--profile", choices=PROFILES, default="status")
    cmd.add_argument("--enable-paired-interactive", action="store_true")
    cmd.add_argument("--include-telegram-settings-reader", action="store_true",
                     help="Add an independent bound read-only settings child, never a messaging channel")
    cmd.add_argument("--output", type=Path, required=True, help="New policy TOML file; never overwritten")
    args = cmd.parse_args(argv)
    try:
        write_new(args.output, args.market, args.profile, args.enable_paired_interactive,
                  args.include_telegram_settings_reader)
    except (ValueError, OSError) as exc:
        cmd.exit(1, f"Watchlist provisioning stopped: {exc}\n")
    print(f"Prepared {args.market} {args.profile} policy only; no gateway or credential operation.")


if __name__ == "__main__":
    main()
