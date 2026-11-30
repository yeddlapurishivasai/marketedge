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

The [India Swing](http://127.0.0.1:42617/agent/india_swing) and [US Swing](http://127.0.0.1:42617/agent/us_swing) chats can show live watchlist status and, when explicitly enabled, generate an **unpublished force preview**. Use the direct runner for normal publication. A 409 is a block, not an empty watchlist. Planner credentials cannot execute entries.

Opening a conversation displays saved replies; it does not refresh the watchlist. A status question calls `paper_get_context` in that turn; an explicit manual force request calls `paper_force_watchlist_preview` instead. Neither an earlier plan ID nor a previous request to force is authorization for a new preview.

**Coordinated upgrade required:** preview and deploy the reviewed DACPAC (including `portfolio.WatchlistBudgetReservations` and the watchlist state constraint), then the API, native runner, gateway MCP and skills. Disable old watchlist jobs before cutover. The old `/agent/context` and `/agent/plan` paths are retired; a mixed-version pilot must fail closed. No code change automatically enables scheduling or grants identities.

On the paired Windows pilot, build the local release executable with `cargo build --locked --release --manifest-path .\src\MarketEdge.Claw\Cargo.toml`. Use the pilot's current-user DPAPI planner credential in `%LOCALAPPDATA%\MarketEdge\Claw\production-planner.credential.xml`. For paid preparation, provision `MARKETEDGE_FOUNDRY_ENDPOINT` (the approved Azure `/openai/v1/responses` URL) and `MARKETEDGE_FOUNDRY_API_KEY` from the operator's secret store, not from chat. Verify the deployment named `gpt-6-sol` is GPT-6 Sol **Global Standard**, billed at no more than $2/M input and $10/M output in the short-context tier. Do not bind a pricier deployment or silently fall back to another one.

```powershell
.\scripts\Invoke-ClawWatchlist.ps1 -Market india           # status only; no model, submission or trade
.\scripts\Invoke-ClawWatchlist.ps1 -Market india -Prepare  # prepare only if no accepted plan exists
.\scripts\Invoke-ClawWatchlist.ps1 -Market india -Force    # manual test: generate alternatives, never publish
```

Status only reads `GET /agent/screen`. `-Prepare` first reconciles waiting items, then reads the same screen. An accepted plan (including zero picks) replays without a model call. Otherwise Claw screens **every fresh eligible summary**, ranks up to ten unique finalists, and requests full detail only for the finalists that fit the budget. It validates the final selection against the snapshot and reports the API receipt, not model prose.

**Testing an already accepted plan.** In a new India Swing chat, send: **“Run the India watchlist skill in force mode now. Show me the new proposed watchlist, the ranked finalists, and which of them received full review. Do not publish or trade.”** Approve the portfolio's `marketedge_india_paper__paper_force_watchlist_preview` call with `{"mode":"force"}` when prompted. Use the corresponding US chat for US Swing. “Show my watchlist” reads status only; mentioning or asking about force mode without requesting a run does not authorize spending. Do not add the preview tool to scheduled jobs or auto-approval.

The tool invokes the same native **unpublished preview** as manual `-Force` (`-Prepare -Force` also works). It does not reconcile, delete or replace the accepted plan, create watchlist entries, or trade. A waiting ticker such as CUPID stays excluded. Read `proposedWatchlist` for the final picks; `rankedTickers` and `reviewedTickers` are not buy lists. The result returns `status: "preview"`, `published: false` and the existing `acceptedPlanId`; it is not a new plan receipt. An empty preview is valid. If there is no accepted plan yet, use normal `-Prepare`.

**Save and approve are separate manual planner operations.** `POST /api/portfolios/{id}/agent/preview/save` accepts the funded preview's `snapshotId`, ordered finalist `tickers` and validated `selection`, and returns an immutable `proposalId`. Saving does not add a setup or fund a second attempt. An empty unfunded screen does not need saving. Subsequent `POST /api/portfolios/{id}/agent/preview/{proposalId}/add` accepts **only** `{"tickers":["MANKIND"]}` from the same authorized planner; it cannot accept prices or terms from chat. Neither route accepts `scheduledSession`. Approval must precede the target open (or the close of the provisional evidence session). Changed evidence, calendar, plan, owner actions or risk/capacity conflicts block a fresh addition; the caller must not substitute old chat text.

The add receipt separates `added`, `alreadyWaiting` and `resultingWatchlist`. If CUPID already waits and MANKIND is approved, CUPID keeps its entry levels, rank, thesis and original expiry. MANKIND takes the next append rank and the proposal's original ten-session boundary. Replaying a committed subset within the same plan/session returns its original receipt, not a fresh status or permission to restore a removed entry. Neither a replay nor a pure duplicate sends a new notification. Normal plan replay still reports only the original publication. Approval is not a fill; execution still checks its live regime, marks, fees, 2% risk and cash limits.

By default, force uses the **same** per-portfolio, per-target spending reservation as normal planning. A failed or uncertain call does not restore that allowance. For this **India Swing retest only**, an operator may issue up to **two additional one-use preview tickets** bound to the India portfolio, target session and accepted plan. Each allows at most **$0.20** of planner inference. The runner rejects a funded-ticket marker on a US binding before reservation or inference; ordinary US previews still use their original allowance. The user must request and approve each chat preview separately. There is no automatic paid retry, no refund/reset of a used ticket, and no additional allowance for publication, schedules or other portfolios. With no remaining ticket, a further paid preview is refused. No eligible new names means no model call.

**Budget:** The normal reservation has a $0.13 target and a $0.15 hard ceiling, including both passes, prompts and capped output/reasoning. Two test tickets at $0.20 each authorize at most **$0.40 extra**. Merely saying “increase the budget” in a model prompt cannot change either bound; the runner verifies the authorization from MarketEdge. The preview does not feed chat history to either pass. **ZeroClaw's own chat turns for tool choice and displaying results are separately billed**; use the direct runner to avoid them. A durable reservation covers one attempt before the first paid planner call. A reservation is an authorization limit, not a bill. Never substitute an empty list for a denied, failed or incomplete screen.

Claw keeps all ranked finalists (up to ten) when their complete charts fit the hard ceiling. It logs `target_exceeded=true` when the bound uses the $0.13–$0.15 headroom. It drops only the lowest ranks when necessary to fit the hard ceiling or context limit; it never cuts the initial universe or truncates a chart.

Each pass allows up to 2,048 output tokens normally, or 4,096 on a separately funded test ticket, including reasoning. Reaching that limit can end a response before the ranked JSON is complete even if the input fit the context window. If Foundry returns an incomplete response, Claw reports which pass stopped, discards partial output and does not retry. The reservation or ticket remains used; its full face value is **not** the invoice. The runner's `watchlist_inference metered` log records the input/output usage for that pass, excluding the surrounding chat.

**Waiting setups:** new nightly picks are additions, not replacements for every prior watchlist row. Pending and held names are not screened again. Each waiting idea keeps its original entry terms and last allowed verified session (ten sessions inclusive). Reconciliation retires an expired setup or one whose completed close invalidates its stop; missing data or a temporary gap above the entry ceiling is not proof of failure. Neither reconciliation nor expiration closes a holding. Use Activity to distinguish a removed setup from an actual exit.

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
2. Use `Invoke-ClawWatchlist.ps1 -Market india` for status, and add `-Prepare` only when you intend to run. Compare the receipt to the **Watchlist** and **Activity** tabs. `created: false` is a replay, not a new selection. The watchlist can also contain unexpired items carried from earlier plans. On a weekend, planning targets the next verified session.
3. Before testing the action skill, confirm the market chat has its own `paper_run_swing` tool **and** the execution principal has an owner-authorized `canExecute` grant on this portfolio. Installing a skill is not a grant. Do not use the planner credential for this. For India, **Connect Zerodha / Re-login** in the production India Options page if the owner's saved session is not current. A fresh Yahoo observation is not permission for a Yahoo fill: that is controlled independently by the API.
4. For a test that cannot trade even during an open session, run `cargo test --locked --manifest-path .\src\MarketEdge.Claw\Cargo.toml after_hours_` from the repo. It uses a simulated closed session with a ready watchlist, a holding and a pending close. After binding the updated tool, an actual manual action **outside verified exchange hours** returns `status: "market_closed"` and **“Outside market hours. I cannot update this paper portfolio. No trades were opened or closed.”** There is no committed run ID. If the tool or grant is missing, expect an unavailable/authorization message instead, not a claim about market hours.
5. During a verified open session, after at least the first five-minute bar has closed, send **“Run the Swing action skill once now, in manual mode. Return the committed run ID and the entries, exits, stop changes or skips. Do not schedule another run.”** This is an action, not an entry preview; it may change the paper portfolio. Check **Positions** and **Activity** afterward. Repeating in the same window should return the original receipt. Never switch to the generic position tool to force a fill.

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

- Import a vetted open-session calendar using the DBA `[portfolio].[ImportExchangeSessions]` procedure. The JSON array has `{ "market", "date", "open", "close", "source" }` objects; times include UTC offsets, dates are exchange-local, and each row links to the authoritative calendar source. Omit holidays. Supply at least ten upcoming sessions and the previous completed session. Owners can subsequently use **Settings → Exchange calendar → Extend from official calendar** to fetch published dates and add missing sessions through the same procedure; they cannot supply arbitrary session rows. Reconcile cancellations or conflicting times with the database administrator before any domain automation is active.
- The [Swing data lookup](./SwingPortfolioContext.md) uses the latest completed weekly Stage 2 run and the available data for the current or most recent exchange session. Schedule after hours; an intraday run may have incomplete coverage and a provisional candle. No manual certification is required for Claw.
- Configure and grant two distinct Entra application service principals (or managed identities). After connecting to Microsoft Graph in the intended tenant, use [Set-PortfolioAgentAppRoles.ps1](../scripts/Set-PortfolioAgentAppRoles.ps1) with the existing API application ID and the two service-principal **object IDs**. The script adds only the dedicated roles, does not create secrets, and supports `-WhatIf`. Using an owner user token, bind each principal via `PUT /api/portfolios/{id}/grants/{principalId}` with either `{ "canPlan": true, "canExecute": false }` or `{ "canPlan": false, "canExecute": true }`; both false revokes access.
- For India Swing, the portfolio owner signs in each morning at **India → Options → Connect Zerodha** (or **Re-login**). This is separate from signing in to MarketEdge with Microsoft. The connected runner authenticates to MarketEdge as its portfolio-scoped execution identity. It does not need a Kite login, broker token, Kite app key, or local NSE instrument map.
- For each eligible India symbol the runner first reads `GET /api/portfolios/{id}/agent/kite-candle?ticker=...&windowEnd=...`. MarketEdge uses the bound owner's saved broker connection **server-side** and returns the completed Kite candle or a feed-specific status, never the broker credential. For a missing/expired login, missing candle, or identified Kite outage/configuration/entitlement problem, Claw tries its [local yfinance helper](../src/MarketEdge.Claw/python/README.md) for the **same completed NSE candle**. The resulting observation is labelled `yahoo`, not `zerodha`. This fallback is in the adapter, not the Kite API endpoint. Re-login restores Kite priority on the next lookup without restarting the agent.
- An unauthorized portfolio, wrong candle window, malformed API response, or inability to reach MarketEdge is not a Yahoo fallback condition. Yahoo data may be delayed or absent. A missing matching bar is not a fill; a helper failure after a Kite outage is reported as `yahoo-fallback-unavailable`. As in the US, simulated fills from Yahoo require `Portfolios:AllowYahooFills` (default off).
- Test session readiness and observation semantics in staging before granting execution access. MarketEdge still validates the observations submitted to a tick; the tick itself does not independently re-fetch the provider quote.

The [local Rust runner](../src/MarketEdge.Claw/README.md) contains the planning and deterministic monitoring commands. Do not mount the executor credential, feed token, or any broker settings into the planning instance.

Claw is the only supported trigger for watchlist preparation, on demand or on its schedule. The [India](../src/MarketEdge.Claw/skills/india-swing-watchlist/SKILL.md) and [US](../src/MarketEdge.Claw/skills/us-swing-watchlist/SKILL.md) skills describe status and operation; the direct runner sends the [screen rubric](../src/MarketEdge.Claw/prompts/long-swing-screen.md) and [detailed selection contract](../src/MarketEdge.Claw/prompts/long-swing-selection.md) in separate, bounded model calls. MarketEdge validates submissions only for an application with `Portfolio.Plan` and an explicit planning grant. Opening the Watchlist tab or refreshing it cannot start a run. Refresh installed skills after edits and rebuild the runner when either embedded prompt changes.

Manual and scheduled Claw runs publish through the same MarketEdge agent endpoint without opening positions. Published plans, including those with zero qualified setups, appear in the Watchlist and Activity tabs.

An accepted plan receipt lists that publication's new selections, not the current waiting queue. Pending setups retain their original entry band, stop, size, rank, thesis and ten verified-session lifetime (both endpoints inclusive). They stay on the Watchlist even if a later plan has no new picks. An earlier plan’s replacement nomination does not authorize a later swap.

`POST /api/portfolios/{id}/agent/watchlist/reconcile` requires the planner application role and the portfolio planning grant. Send no body; scheduled runs pass the same `?scheduledSession=YYYY-MM-DD` as planning. Call it before screening or deep review; reading context or refreshing the UI never writes. Reconciliation expires past-due rows and invalidates setups already held or with an observed completed close at/below the planned stop. The trade tick repeats this check before buys and also uses its permitted, current-window completed candle. Missing prices, absence from a later scan, a wick below the stop, and gaps above the entry ceiling do not retire a setup. Each transition is audited; a no-change replay doesn't advance the revision.

Treat the skill Markdown as strategy source, not just tool documentation. Its field guide and select/pass examples must match both transports: the planner's `CONTEXT` + one candidate per line and the API's `session.date` + `candidates[]`. For example, a confirmed daily low ID can anchor a plan; a five-minute `in_band` observation cannot prove breakout volume or an actual fill. Change and test the evidence contract before adding a rule that requires a signal not currently supplied.

**Finite-capital Long Swing policy (paper).** Every new plan selection records its setup, observable confirmation, invalidation and relative priority. Watchlist rank is the order in which the engine considers *executable* picks; confidence is not a calibrated probability. Old accepted plans replay unchanged. A hard cap of three open Swing holdings (including protected ones) applies in addition to the regime's at-risk slots, available cash and the 2% planned-loss cap.

Five verified session **closes** after entry, including the entry session once it closes, make an unprotected holding eligible for review if its mark is below `entry + 0.5 * (entry - initialStop)`. A profitable but slow holding can qualify; a stop already at entry or above does not. This is a paper-policy default, not a proven performance threshold. The top-ranked selection can optionally nominate one specific holding and explain why it deserves the capital more. The nomination is not an exit signal by itself: protective and user exits run first; normal buying uses available slots/cash first. Otherwise, sell and buy together only if both marks, the original stop evidence, post-exit sizing, cash and regime allow the switch. No executable replacement means keep the holding. This rule does not age or liquidate generic agent-managed lots.

Release the new thesis table via a separately reviewed DACPAC plan before upgrading the API and Claw adapter together. Previously accepted plans have no backfilled thesis or replacement authorization. The standalone Rust shadow fixture can identify a candidate that needs a server rotation check; only MarketEdge has the calendar, durable fills and transaction needed to book both legs.

**Regime override:** use the acting portfolio's verified exchange regime, never the label saved with yesterday's plan. Mixed and Caution allow up to one concurrent at-risk Swing position; Risk On and Selective Risk On allow up to three. On verified Risk Off, the next authorized Swing evaluation exits all open Swing holdings with a permitted current-window price (regardless of P&L or age) and does not enter or rotate. An unpriced holding stays open and is reported in the receipt. No new entries are allowed on stale or unavailable data; normal stop and owner-close handling continues, without blanket liquidation. The read-only entry check and nightly planning never liquidate holdings.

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

For the US portfolio use its own UUID, calendar and `us_swing` label. Previewing requires no MCP binding or model. Each future verified session produces:

| Skill | When | Normal India session (IST) | Normal US session (ET) |
|---|---|---|---|
| Swing, morning | 30 minutes after actual open | 09:45 | 10:00 |
| Swing, afternoon | 30 minutes before actual close | 15:00 | 15:30 |
| Watchlist for the next session | After actual close (default delay 60 minutes; configurable) | 16:30 | 17:00 |

On a US 13:00 early close the afternoon Swing opportunity is at 12:30 ET and the default watchlist at 14:00 ET. The preview emits UTC windows, stable keys and worker lanes, not chat cron commands or direct launcher arguments. Past slots are omitted. Use the [owner-enabled unattended worker](unattended-paper-schedule.md) for dispatch: it claims the verified session and slot from MarketEdge without a second chat, per-run approval or manual fallback.

Planning and execution remain different. A watchlist is for the **next** session. Swing uses a plan accepted for the **active** session for entries; an absent plan does not authorize entries or disable protection for existing Swing holdings. A read-only entry review is not an action run. Configure the worker's bound execution identity, its portfolio grant and permitted fresh quote source before enabling Swing jobs. Do not grant the interactive process new write permissions.

For the connected staging dry run, start the executor image with the **`paper-shadow-monitor`** command instead of its default `paper-monitor`. It reads portfolio state, checks the open holdings and that session's watchlist, and emits JSON with source, observation time, age and missing/stale tickers. It does not submit ticks or user Close requests. Capture both scheduled slots per market and review completeness before using the execution command.

### Telegram and unattended paper jobs

See [Telegram for Claw paper portfolios](./telegram-paper-portfolios.md) for topic setup, what can run unattended, and the difference between previewing and adding picks. Use only a verified owner/group/topic binding. A Telegram message cannot choose an arbitrary portfolio, publish, execute a trade, force the exchange open or change a schedule.

Use **committed receipts**, not model prose, for notifications. A chat force preview is explicitly labelled unpublished. Replaying a plan or tick must not rebroadcast it. Failed deliveries retry only the message. Deployment alone does not link a Telegram owner, enable a topic, register live paper jobs or provision an executor.
### Opt in to manual watchlist previews in the paired gateway

`scripts/Set-LocalClawChatPreview.ps1` is a local, release-pinned opt-in for
`india_swing` and `us_swing`, not an Azure deployment or an executor binding.
Run `-Mode Preflight -ManifestSha256 <reviewed chat-preview manifest SHA>` first.
Only after explicit approval and with both chats idle, use `-Mode Release
-ParentVerifiedGo` with the same digest. `-Mode Rollback -ParentVerifiedGo`
restores the prior planner, skills, and exact protected configuration. The
Windows direct runner is not changed by this chat-only switch.

The two market planners reuse only the existing `custom.marketedge_foundry`
`gpt-6-sol` Responses profile on the allowlisted resource. The provisioner
copies its native encrypted envelope **inside the same volume**. Only ZeroClaw
unwraps it for the child; there is no key lookup in Azure or export to the
host. The rollback config stays on that volume, owned by the gateway user and
mode 0600. Re-stage rather than bypass a profile mismatch, key rotation, or
config drift. Do not copy the volume's native key or inspect child environments.

Only the matching supervised agent may request `paper_force_watchlist_preview`
with `{"mode":"force"}`. Its full market-prefixed name is in `always_ask`, never
`auto_approve`; existing always-ask rules and stricter status approvals are
preserved. A denial, timeout, or channel without an operator approval prompt
means **stop without calling the tool**. Do not retry through a different
channel, agent, or direct runner. A configured approval route that would fall
back to the originator is rejected rather than silently weakened. The 420-second MCP
timeout accommodates two 120-second inference calls and API work. Scheduling
remains disabled. Approval can result in a real budget reservation and paid
model calls; **never invoke the preview to verify installation**.

To recheck approval without spending, run `scripts\tests\Test-NativeChatPreview.ps1`
with `-CandidateBinary` pointing to the release Linux ELF. The fixture starts a
paired ZeroClaw gateway on isolated loopback. The real planner provides tool
discovery; a test double intercepts dispatch. For both aliases, deny → approve
once → deny must produce exactly one inert marker and a fresh approval prompt
on every request. No preview reaches the Rust tool or a live provider.
