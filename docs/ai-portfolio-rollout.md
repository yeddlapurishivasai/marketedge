# AI portfolio rollout

## Local ZeroClaw standby

With Docker Desktop running in Linux-container mode, run `.\scripts\Start-LocalZeroClaw.ps1` from the repository root. This starts the official ZeroClaw 0.9.0 image pinned by digest and verifies its CLI status. It does not publish ports, connect to MarketEdge, start a model call, or mount credentials. The named volume preserves ZeroClaw's local settings. Stop standby with `docker stop marketedge-zeroclaw`; restarting it does not delete the volume.

For the local dashboard, run `.\scripts\Start-LocalZeroClaw.ps1 -Gateway` and open [http://127.0.0.1:42617](http://127.0.0.1:42617). This starts a separate loopback-only instance (`marketedge-zeroclaw-gateway`) with pairing required, no MarketEdge credentials, and the scheduler disabled.

If the dashboard asks for a pairing code, generate one from **PowerShell on the host**:

```powershell
docker exec marketedge-zeroclaw-gateway zeroclaw gateway get-paircode --new --host 127.0.0.1 --port 42617
```

Enter the code directly into the dashboard. Do not paste it into chat. Without `--new`, the command only displays an active code, if one exists. `--new` keeps existing pairings; `--rotate` revokes them all. Docker Desktop's **Exec** tab cannot open a terminal in the pinned distroless image because it has no shell. The host command invokes ZeroClaw directly without a restart.

Stop the dashboard with `docker stop marketedge-zeroclaw-gateway`; the original standby container is unaffected.

To refresh skills on the **already configured, paired local pilot** (not a fresh standby), run this with PowerShell 7.4+ and the pinned ZeroClaw and Python 3.12 slim helper images available locally:

```powershell
.\scripts\Install-LocalClawSwingSkills.ps1
```

The installer checks the existing skill and MCP bindings and refreshes the four market-specific skills. For an agent with the corresponding bound tools it also installs `paper-position-fills` and/or `paper-swing-actions` on that **same agent**. It audits the Markdown and copies only changed files into `marketedge_india` and `marketedge_us`. It restarts the same gateway only if a file changed. It does not create agents, change grants or pairings, enable the scheduler, or start a run.

On the configured production pilot gateway, open [India Swing](http://127.0.0.1:42617/agent/india_swing) or [US Swing](http://127.0.0.1:42617/agent/us_swing). Each has separate market skills and a portfolio-bound planner MCP server. Ask the agent to run its watchlist skill to start planning on demand. For a read-only preflight, ask the agent to invoke its `paper_get_context` tool only. An HTTP 409 is a block, not an empty watchlist; check the returned error before trying to publish. The planner credentials cannot execute entries, and the market-specific entry skills do not grant an executor or enable the scheduler.

### Bind the optional manual Swing action on this paired pilot

`.\scripts\Set-LocalClawSwingBinding.ps1` with **no arguments** checks the live pairing, scheduler and market bindings without loading a credential or changing anything. A planner-only result is valid: the owner can inspect sessions and run the watchlist; an installed entry-review skill is not execution permission.

Prepare the reviewed Rust release and Python 3.12/yfinance bundle locally. The bundle packages the executor target’s pinned libraries into a private venv that is verified against the **same official gateway image**; it does not install system libraries into the gateway, start a monitor, or expose a new port:

```powershell
docker build --target executor -t marketedge-claw-executor:manual-rollout .\src\MarketEdge.Claw
docker build -t marketedge-swing-gateway-bundle:manual .\scripts\local-claw-swing
```

Only the portfolio owner/administrator authorizes `Portfolio.Execute` and an execute grant on each intended portfolio. No `Portfolio.Plan` or generic position grants are needed. Leave Yahoo fill opt-in unchanged. After authorization, the operator supplies `%LOCALAPPDATA%\MarketEdge\Claw\production-executor.credential.xml` (current-user DPAPI `PSCredential`, username = approved executor **application client ID**; ACL restricted to owner/SYSTEM/Administrators). Never print, paste or pass the secret on a command line. Bind only the markets actually authorized:

```powershell
.\scripts\Set-LocalClawSwingBinding.ps1 `
    -CredentialPath "$env:LOCALAPPDATA\MarketEdge\Claw\production-executor.credential.xml" `
    -ExecutorClientId $approvedExecutorAppId -OwnerAuthorizedMarkets india,us
```

This installs the bundle into the **existing container**, not its named configuration volume. It checks the Rust binary against the installed planner release and uses a separate per-market `paper-swing-mcp` process with a clean environment. A per-container local OpenSSL key seals the execution credential; only the AES-GCM CMS envelope enters the agent configuration. The private key is in the container layer, outside the agent workspace/volume. The Windows DPAPI file is the recovery source. Treat local Docker administrators as trusted. Do not export the container’s writable layer or commit it as an image. Recreating the container loses this key; do not recreate or overwrite an existing binding for rotation/recovery. Revoke the execution grant to disable access immediately if needed.

The installer refuses unexpected/shared bindings, verifies `tools/list` **before** exposing the tool, installs the action skill on the same agent, and restarts the same gateway. It adds only `marketedge_<market>_swing__paper_run_swing`, **not** to auto-approval. Verification never invokes a tool. Open a new market-agent chat after a successful bind. During a verified open session after at least one completed five-minute candle, the owner can ask **“Run my manual Swing PAPER action now.”** The watchlist skill remains a separate manual operation.

### Manual smoke test from the paired Windows gateway

1. In PowerShell, check the existing gateway and select a market chat:

   ```powershell
   docker ps --filter name=marketedge-zeroclaw-gateway
   Invoke-RestMethod http://127.0.0.1:42617/health | Select-Object status,paired,require_pairing
   docker exec marketedge-zeroclaw-gateway zeroclaw agents list
   docker exec marketedge-zeroclaw-gateway zeroclaw cron list
   Start-Process http://127.0.0.1:42617/agent/india_swing
   ```

   If the existing container is stopped, `docker start marketedge-zeroclaw-gateway` starts it without replacing the volume or rotating the pairing. In the chat, select **Conversation** to inspect or switch its history. Change the URL suffix to `us_swing` for the US portfolio.
2. Send **“Run the watchlist skill once in manual mode for this portfolio. Return the target session, tickers and plan ID.”** Compare the response to the production portfolio's **Watchlist** tab. Once the replay-aware API and adapter are both deployed, an existing accepted plan (`created: false`) is a successful replay; it should not be published again. An older deployment can replace the existing list. To inspect without changing it, ask the agent to call only `paper_get_context` and not submit a plan. On a weekend planning targets the next verified session.
3. Before testing the action skill, confirm the market chat has its own `paper_run_swing` tool **and** the execution principal has an owner-authorized `canExecute` grant on this portfolio. Installing a skill is not a grant. Do not use the planner credential for this. For India, **Connect Zerodha / Re-login** in the production India Options page if the owner's saved session is not current. A fresh Yahoo observation is not permission for a Yahoo fill: that is controlled independently by the API.
4. During a verified open session, after at least the first five-minute bar has closed, send **“Run the Swing action skill once now, in manual mode. Return the committed run ID and the entries, exits, stop changes or skips. Do not schedule another run.”** This is an action, not an entry preview; it may change the paper portfolio. Check **Positions** and **Activity** afterward. Repeating in the same window should return the original receipt. On a closed exchange a configured action tool reports `no verified open exchange session`; if the tool or grant is missing, resolve that separately. Never switch to the generic position tool to force a fill.

For generic paper positions, configure the [position action contract](../src/MarketEdge.Api/SimulatedPositions.md) on the portfolio’s MCP binding. There is one tool, `paper_position`, for **list**, **entry**, **update** (mark to an observed price), and **close**, regardless of instrument type or trading strategy. Publishing a watchlist does not call it. The API checks the requested action’s grant; no per-trade UI enable switch or separate agent per action is needed.

Standby is not the MarketEdge runner. Build the connected planner and executor as separate images so they don't share credentials, processes, or tools:

```powershell
docker build --target planner -t marketedge-claw-planner:local .\src\MarketEdge.Claw
docker build --target executor -t marketedge-claw-executor:local .\src\MarketEdge.Claw
.\scripts\Test-LocalZeroClawHandoff.ps1
```

The test starts disposable, network-isolated containers, runs the actual pinned ZeroClaw binary, and verifies that the mock model sees the genuine Rust MCP prompt. It needs no credentials and never calls MarketEdge. The executor image installs and checks the pinned Python dependencies at build time. For a connected pilot, use `/usr/local/bin/marketedge-swing-shadow` as the planner's MCP executable and launch the executor image separately. Supply only the matching process's credentials from protected local configuration; for a remote API origin, use HTTPS. Do not remove the standby network isolation to run the test.

To test the watchlist-to-entry flow, use the same local images and a local SQL Server instance with shared memory enabled. The command also requires restored .NET projects, `sqlcmd`, `sqlpackage`, and permission to create and drop a disposable database:

```powershell
pwsh -NoProfile -File .\scripts\Test-LocalZeroClawHandoff.ps1 -SqlPaperFlow
```

ZeroClaw calls the local model fixture and validates its selection through Rust MCP. The test passes that exact selection to the MarketEdge portfolio service and verifies that publishing the watchlist does not create a fill. It then checks the scheduled in-band fill, risk, and replay protection. The database and test containers are removed afterward. This does not test the connected HTTP publisher, real model or market-data providers, or production jobs.

## When to deploy

No production deployment is needed for fixture replay, local API/UI tests, or the standalone container. Deploy only when the integrated release candidate passes these checks in a non-production environment:

- The dacpac publishes cleanly against a representative database. The API/UI build and smoke test against that schema. Feature settings default to off.
- Entra tests show that delegated users and independently granted `Portfolio.Plan` / `Portfolio.Execute` service principals cannot impersonate each other, access ungranted portfolios, or access unrelated write APIs.
- End-of-session data readiness and verified India/US session calendars work end to end. ZeroClaw successfully runs the real planning tools and a model can return a valid, snapshot-bound next-session watchlist.
- A local shadow run observes both scheduled slots per market and records source timestamps. Use observation-only mode where the feed does not meet the freshness and data-use requirements.
- Paper account, change-of-regime, restart, duplicate submission, watchlist expiry, queued Close, and protection-without-plan scenarios pass end to end.

Publish the **additive database dacpac first**, then deploy the **MarketEdge API and bundled SPA** with `Portfolios:Enabled` off. Deploy the ingestion worker only if it is part of the finalized-data or scanner publication path for that release. Load a verified calendar and configure narrowly scoped roles and portfolio grants before enabling the feature. Set `Portfolios:AllowYahooFills` only if Yahoo observation timing and permitted use have been verified; it defaults off.

There is no per-portfolio entry switch. Before upgrading the API, review existing executor grants and running monitors: a formerly paused Long Swing portfolio can receive simulated entries at the next eligible tick. Upgrade local monitors and entry-check clients first; old binaries that require `portfolio.enabled` cannot read the new state. Planning alone never places trades. Do not deploy the local ZeroClaw container into production as part of the API rollout.

## Provisioning prerequisites

- Import a vetted open-session calendar using the DBA-only `[portfolio].[ImportExchangeSessions]` procedure. The JSON array has `{ "market", "date", "open", "close", "source" }` objects; times include UTC offsets, dates are exchange-local, and each row links to the authoritative calendar source. Omit holidays. Supply at least ten upcoming sessions and the previous completed session. Reconcile cancellations with the database administrator before any domain automation is active.
- The [Swing data lookup](./SwingPortfolioContext.md) uses the latest completed weekly Stage 2 run and the available data for the current or most recent exchange session. Schedule after hours; an intraday run may have incomplete coverage and a provisional candle. No manual certification is required for Claw.
- Configure and grant two distinct Entra application service principals (or managed identities). After connecting to Microsoft Graph in the intended tenant, use [Set-PortfolioAgentAppRoles.ps1](../scripts/Set-PortfolioAgentAppRoles.ps1) with the existing API application ID and the two service-principal **object IDs**. The script adds only the dedicated roles, does not create secrets, and supports `-WhatIf`. Using an owner user token, bind each principal via `PUT /api/portfolios/{id}/grants/{principalId}` with either `{ "canPlan": true, "canExecute": false }` or `{ "canPlan": false, "canExecute": true }`; both false revokes access.
- For India Swing, the portfolio owner signs in each morning at **India → Options → Connect Zerodha** (or **Re-login**). This is separate from signing in to MarketEdge with Microsoft. The connected runner authenticates to MarketEdge as its portfolio-scoped execution identity. It does not need a Kite login, broker token, Kite app key, or local NSE instrument map.
- For each eligible India symbol the runner first reads `GET /api/portfolios/{id}/agent/kite-candle?ticker=...&windowEnd=...`. MarketEdge uses the bound owner's saved broker connection **server-side** and returns the completed Kite candle or a feed-specific status, never the broker credential. For a missing/expired login, missing candle, or identified Kite outage/configuration/entitlement problem, Claw tries its [local yfinance helper](../src/MarketEdge.Claw/python/README.md) for the **same completed NSE candle**. The resulting observation is labelled `yahoo`, not `zerodha`. This fallback is in the adapter, not the Kite API endpoint. Re-login restores Kite priority on the next lookup without restarting the agent.
- An unauthorized portfolio, wrong candle window, malformed API response, or inability to reach MarketEdge is not a Yahoo fallback condition. Yahoo data may be delayed or absent. A missing matching bar is not a fill; a helper failure after a Kite outage is reported as `yahoo-fallback-unavailable`. As in the US, simulated fills from Yahoo require `Portfolios:AllowYahooFills` (default off).
- Test session readiness and observation semantics in staging before granting execution access. MarketEdge still validates the observations submitted to a tick; the tick itself does not independently re-fetch the provider quote.

The [local Rust runner](../src/MarketEdge.Claw/README.md) contains the planning and deterministic monitoring commands. Do not mount the executor credential, feed token, or any broker settings into the planning instance.

Claw owns the schedule. MarketEdge has no nightly time setting. The owner can also click **Watchlist → Run watchlist** to run planning with the configured Foundry model. Manual runs use the same [India skill](../src/MarketEdge.Claw/skills/india-swing-watchlist/SKILL.md) or [US skill](../src/MarketEdge.Claw/skills/us-swing-watchlist/SKILL.md) that Claw loads, plus the same [selection rules and JSON contract](../src/MarketEdge.Claw/prompts/long-swing-selection.md) that its MCP tool sends. The API packages those files outside the public web root. The Watchlist tab shows the result, not the prompt. Updating a skill requires refreshing the API and the local Claw copy; a selection-rule change also requires rebuilding the planner binary.

Both paths validate and publish through MarketEdge without opening positions. Published plans, including those with zero qualified setups, appear in the Watchlist and Activity tabs.

The planner allows up to 25 seconds for each planning API request. Keep the planner MCP tool timeout at 30 seconds or more. The execution, observation, and token-request deadlines are unchanged.

### Previewing the two skills' schedule

Plan jobs from **verified exchange sessions**, not a Monday-Friday cron or fixed UTC times. Use the planner identity's `GET /api/portfolios/{id}/agent/calendar?from=YYYY-MM-DD&through=YYYY-MM-DD` to get an inclusive calendar (maximum 62 days). The response contains the bound portfolio ID, market, and verified open/close instants. Missing dates have **no jobs**. An empty calendar is not evidence that every date is a holiday; verify calendar coverage before activating a range.

The [schedule preview](../scripts/Get-ClawSwingSchedule.ps1) runs locally and does not register jobs, turn on the scheduler, run a skill, or send messages. Supply the UUID configured in the agent's MCP binding; the script rejects a calendar for a different portfolio. Example using PowerShell 7.5+ with the authorized planner's headers already in memory:

```powershell
Invoke-WebRequest "$api/api/portfolios/$id/agent/calendar?from=$from&through=$through" `
    -Headers $plannerHeaders -OutFile .\verified-calendar.json
$jobs = .\scripts\Get-ClawSwingSchedule.ps1 -CalendarPath .\verified-calendar.json `
    -BoundPortfolioId $id -Agent india_swing -WatchlistMinutesAfterClose 60
$jobs | Format-Table Session, Slot, LocalTime, AtUtc
```

For the US portfolio use its own UUID, calendar and `us_swing` agent. If the bound MCP server aliases differ from the pilot defaults, pass `-PlannerServer` and `-SwingServer`. Each future verified session produces:

| Skill | When | Normal India session (IST) | Normal US session (ET) |
|---|---|---|---|
| Swing, morning | 30 minutes after actual open | 09:45 | 10:00 |
| Swing, afternoon | 30 minutes before actual close | 15:00 | 15:30 |
| Watchlist for the next session | After actual close (default delay 60 minutes; configurable) | 16:30 | 17:00 |

On a US 13:00 early close the afternoon Swing job is at 12:30 ET and the default watchlist at 14:00 ET. The preview emits UTC one-shots (`ZeroClawArgs` for `zeroclaw cron add-at`), accounting for DST. Past slots are omitted. Treat `JobKey` (portfolio/session/slot) as the registration key: compare jobs before installing, replace pending jobs if the calendar changes, and **do not append the same preview twice**. The preview is repeatable; the CLI's `cron add-at` itself is not a deduplicating installer. Leave startup catch-up off: a missed morning job should never be converted into a later manual run.

Planning and execution remain different. A watchlist is for the **next** session. Swing uses a plan accepted for the **active** session for entries; an absent plan does not authorize entries or disable protection for existing Swing holdings. A read-only entry review is not an action run. Configure the execution-side MCP child, its portfolio grant and permitted fresh quote source before enabling the Swing jobs. Give each job only the tools for its own skill, not generic position-writing tools.

For the connected staging dry run, start the executor image with the **`paper-shadow-monitor`** command instead of its default `paper-monitor`. It reads portfolio state, checks the open holdings and that session's watchlist, and emits JSON with source, observation time, age and missing/stale tickers. It does not submit ticks or user Close requests. Capture both scheduled slots per market and review completeness before using the execution command.

### Future command and notification channels

A scheduler, dashboard, or future chat command should invoke the **same portfolio-bound skill**. A future Telegram command must map a verified sender/chat to an allowed portfolio and skill server-side; never accept an arbitrary portfolio ID, tool name, price, or service credential from a message. Interactive Swing calls use manual mode; a message cannot force the market open or bypass the execution rules.

Use the **committed tool receipt**, not the model's narrative, as notification input. For watchlists report the target session, selection count and symbols (including a successful empty list). For Swing report fills, exits, stop changes and skipped/no-action outcomes from that run, not everything in portfolio history. Deduplicate future delivery by `(portfolioId, skill, committed run ID, destination)`. An explicit repeat can reply with the prior result without a second broadcast. A failed delivery may retry the **message**, never rerun the model or trade. Reliable background delivery will need its own persisted delivery state; no Telegram channel, bot token, inbound command listener, or sender is configured by this feature.
