# Restricted Telegram gateway

Use the pinned ZeroClaw v0.9.0 image digest in `test-pinned-gateway.ps1`. This is a **separate paired loopback instance** with its own config, state and token, not another client of the pilot. Keep the listener and gateway on the same isolated loopback; do not publish the port. The paired bearer is an administrative credential for this dedicated gateway: keep it in the listener's protected environment, never pass it to the model, share it with another client, or expose it to a gateway child. Keep the installed configuration, executable and MCP launchers operator-owned and immutable to the listener/model. Stop the listener before changing/reviewing/restarting the gateway; preflight is not an atomic lock against concurrent administrators.

Use `gateway.v0.9.0.toml` as the **synthetic fixture and starting point**, not a deployment config. Provision the fixed `telegram_<market>_read` and `telegram_<market>_preview` aliases only; remove both aliases and their profiles, bundles and servers for any unused market. Use separate stdio children per alias. Replace each fixture child command with an absolute Python path and args of this form:

```toml
args = ["-IB", "/opt/marketedge/telegram/gateway.py", "launch-child",
        "/opt/marketedge/bin/marketedge-swing-shadow", "india", "read",
        "00000000-0000-4000-8000-000000000001"]
env = { MARKETEDGE_PAPER_MARKET = "india", MARKETEDGE_PAPER_PORTFOLIO_ID = "00000000-0000-4000-8000-000000000001" }
```

Set the actual market and portfolio ID in both argv and the server's `env`. Both roles in a market must match the daemon's settings MCP portfolio. ZeroClaw masks MCP environment values in its config API, so the client checks that the binding keys are present and that the visible argv matches the daemon mapping. The launcher independently checks the actual environment values before it starts `paper-mcp`. If they disagree, the child publishes no tools and the gateway client rejects the runtime inventory before sending a prompt.

Configure an approved model provider and supply separate least-privilege child credentials via protected environment injection. The launcher passes only allowlisted planner variables and minimal OS variables, and only the preview role receives Foundry credentials and sets `MARKETEDGE_PAPER_CHAT_PREVIEW=1`. Do not grant publication, position, execution, or brokerage capabilities. Replace fixture provider credentials/endpoints; do not put real credentials into checked-in TOML or argv. No agent may have generic tools or delegation. The pinned gateway needs `tools.optional = ["*"]` to wire WebSocket approvals; exact per-alias `allowed_tools` and live inventories still exclude other tools, independently of any skill prompt.

Pair manually in the isolated instance. An operator must review the authenticated, normalized `GET /api/config` output from that instance, including expected launch paths and args, and pin the digest of that **reviewed** output. Do not fetch-and-trust on each run or print the config to service logs. For an already reviewed config file:

```powershell
Get-Content -Raw .\reviewed-effective-config.json | python -B .\src\MarketEdge.Claw\telegram\gateway.py
```

Set these in the listener service environment:

| Variable | Value |
|---|---|
| `MARKETEDGE_TELEGRAM_GATEWAY_PORT` | Dedicated loopback port, e.g. `42617` |
| `MARKETEDGE_TELEGRAM_GATEWAY_TOKEN` | Protected pairing bearer |
| `MARKETEDGE_TELEGRAM_GATEWAY_MARKETS` | `india`, `us`, or `india,us` |
| `MARKETEDGE_TELEGRAM_GATEWAY_CONFIG_SHA256` | Lowercase digest from the reviewed config |

Use Python 3.11+ and `websockets` 15.x or 16.x. Startup and every turn check drift/reload state, the pinned effective config, exact aliases, exact market/portfolio binding and per-alias runtime tool inventories before submitting any model prompt. `/status` renders only a fresh, matched manual context-tool result. `/ask` can return model prose without a tool call. `/preview` uses a fresh session, forwards at most one native approval for `mode: force`, and renders only a matching tool result marked `published: false`. Status and preview ignore the outer model's prose. A force preview can incur the existing budgeted inference charge and save an unpublished proposal, but cannot publish or trade. Client failures are not retried.

From the repository root, run `python -B -m unittest discover -s src\MarketEdge.Claw\telegram -p test_gateway.py` and `.\src\MarketEdge.Claw\telegram\test-pinned-gateway.ps1`. The latter requires the existing executor fixture image and pinned ZeroClaw image locally; it uses Docker `--network none`, synthetic MCP/model endpoints, and no production volumes or credentials. Its first chat turn verifies that a fresh preview socket can request approval before any status turn. If the gateway does not request approval, the client fails closed without warming up, retrying, or changing the approval policy.
