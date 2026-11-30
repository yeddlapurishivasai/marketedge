# Running the portfolio-bound paper scheduler

MarketEdge SQL owns the opt-in, verified exchange calendar, paper portfolios and run history. The **native ZeroClaw daemon** is the only clock on `market-edge-claw-01` (`MARKETEDGE_NATIVE_CRON=1`). Config → Agents → the market agent → Cron lists one watchlist job and two paper jobs. Paper jobs run at fixed regular-session times on weekdays, not every five minutes. The former independent dispatcher is retired; do not install parallel workers.

The [paired owner dashboard](claw-container-access.md#owner-checks-after-deployment) also supports native job management in **Automations** without granting general configuration or admin access. Pausing/deleting a job or disabling the native scheduler can stop automatic wakes. Existing agent command/tool restrictions remain in force; the portfolio's SQL opt-in gates native paper jobs.

| Workflow | Native trigger |
|---|---|
| India watchlist | 22:00 IST on each Indian trading day |
| US watchlist | 05:00 IST the morning after each US trading session |
| India paper morning / afternoon | 09:45 / 15:00 Asia/Kolkata, Monday–Friday |
| US paper morning / afternoon | 10:00 / 15:30 America/New_York, Monday–Friday |

**Watchlist triggers always execute:** a scheduled wake or the dashboard's **Run** action starts the same explicit owner watchlist workflow, with a fresh invocation ID. It is not admitted only during the five-minute nightly SQL slot. The enabled native job controls automatic watchlist wakes; the SQL paper schedule opt-in is not a manual watchlist gate. Non-trading-day wakes can screen the next verified session, and existing accepted plans can be screened for additions. Normal per-run model-budget, data, portfolio-binding and selection checks remain; this does not force trades or fabricate a trading session. Results and failures appear in native run history and SQL watchlist activity, not as SQL scheduled watchlist claims.

These paper triggers are open+30 / close−30 for **regular sessions**. The US timezone follows daylight saving automatically. Fixed cron does not skip exchange holidays or move the afternoon trigger on an early-close day: a closed market returns `market_closed` without trading writes. There is no extra early-close wake, by design. Native catch-up is off by default; turning it on can dispatch overdue native jobs, but cannot fabricate historical fills.

**Manual runs:** `Run paper trading now` in the paired gateway or linked owner Telegram, and **Run** on a native paper automation, can be requested repeatedly outside the two scheduled slots. The API has no manual run quota or open+30/close−30 admission gate. It selects the latest completed five-minute candle during a verified open session and retains authentication, portfolio binding, paper-only execution, fresh-data/risk checks and per-candle fill idempotency. Repeating the same candle returns `already_processed`; a later completed candle can produce another evaluation. Native paper jobs still honor the portfolio's schedule opt-in; direct owner chat/Telegram commands do not require that opt-in.

Native paper calls carry the SQL schedule version read before dispatch. The API checks that the setting is still enabled at that exact version both before collecting candles and inside the locked fill transaction. Disabling or changing the schedule cannot turn a refused slot claim into an unfenced automatic evaluation. Direct owner chat/Telegram paper commands omit this native guard and remain usable when unattended scheduling is off.

**Paper completion and Telegram:** a native paper run delivers its committed outbox summary through the API's existing encrypted bot credential; it does not require the retired standalone Telegram listener. This honors the enabled, verified topic and **trade notifications** setting, including summaries of no-action runs. Saving an outbound-only topic does not enable scheduled notifications. Multipart summaries retain their committed snapshot and delivery IDs; replays never resend confirmed or uncertain parts. Changes to the bot or topic cancel the old destination rather than rerouting portfolio data.

Native paper run history includes the JSON receipt on stdout, with `telegram.status` and `telegram.sent`. `claw schedule: Us morning succeeded` describes the paper evaluation only, not a Telegram acknowledgement. `telegram.sent: true` confirms all message parts. Disabled notifications are reported explicitly without changing execution success. Unconfirmed delivery makes the native command report an error **after** recording a successful paper evaluation; inspect Telegram deliveries and Activity, and retry only the message, never the paper tick to recover a missing notification. Old receipts without delivery metadata remain unconfirmed and are not rebroadcast automatically.

In either paired market chat, `Dry run schedule` **only reads** the upcoming verified SQL windows: it does not claim, call Foundry, trade, or send Telegram, and is not a preview of edited native cron expressions. The signed-in owner's **Settings → Unattended Swing schedule** shows claimed verified-window attempts separately. Native paper runs outside those windows are recorded in native run history and SQL paper receipts, not as scheduled slot claims. Disabling a book prevents native paper dispatches and new claims; it does not block direct manual commands. The gateway uses its existing API managed identity and Foundry credential; pairing and Telegram are not scheduler credentials.

## Extending the verified exchange calendar

Open the Long Swing portfolio's **Settings → Exchange calendar**. The card shows the latest verified session, the number of future sessions, and whether there is enough coverage for a watchlist's ten-trading-session lifetime. A weekday trigger is not a verified session: holidays and early closes still need exchange evidence. Nine future sessions are insufficient even when tomorrow's paper-run windows exist.

Choose **Extend through (exchange-local date)** and click **Extend from official calendar**. The API fetches published NSE cash-equity or NYSE holiday/session information for that market. It verifies the requested range (up to 180 days ahead), includes recent session coverage, and uses the existing `[portfolio].[ImportExchangeSessions]` procedure to add only missing sessions. The calendar is shared by all portfolios in that market. Published holidays, special hours and US daylight saving are retained; an unpublished year, unavailable source or conflicting saved session fails explicitly rather than assuming ordinary weekdays. Existing times and provenance are not silently replaced or deleted; discrepancies require administrator review.

Only the signed-in portfolio owner can extend the calendar. Planner, executor and Telegram transport tokens cannot call this settings operation. The request accepts an end date, not client-supplied sessions or arbitrary source URLs. Repeating an extension does not duplicate sessions. An extension records a portfolio activity entry but never enables scheduling, reserves model budget, publishes a watchlist or evaluates paper trades.

The read-only status endpoint is `GET /api/portfolios/{id}/calendar`; the owner extension endpoint is `POST /api/portfolios/{id}/calendar/extend` with `{"through":"2026-12-31"}`. This is separate from the planner's existing `GET .../agent/calendar`. If a nightly run failed for insufficient coverage, extend and check readiness before explicitly requesting another run. A later data-readiness or budget error remains a separate prerequisite and is not bypassed by calendar maintenance.

## Alternative standalone worker deployment (not for the Azure gateway books)

The remainder describes the separate lane-based installation for other deployments, not the embedded gateway. See also the [standalone worker runbook](../deploy/ClawPaperWorkers.md).

1. Build the matching API, SQL DACPAC and `src\MarketEdge.Claw` release binary (`cargo build --release --locked`). The database needs `portfolio.SwingSchedules` and `portfolio.SwingScheduleJobs`; neither table has enabled defaults or seed jobs. Follow the normal schema-first approval process. Do not start a parallel `paper-monitor` or register a chat/cron job for the same automation.
2. Provide two isolated process environments **for each** Long Swing portfolio. Both must have the same fixed `MARKETEDGE_PAPER_API_BASE`, `MARKETEDGE_PAPER_API_APP_ID`, `MARKETEDGE_PAPER_PORTFOLIO_ID`, and `MARKETEDGE_PAPER_MARKET` (`india` or `us`). Keep time synchronized. Use the existing [bound API credential and feed configuration](../src/MarketEdge.Claw/README.md).
   * Planner: dedicated `MARKETEDGE_PAPER_PLAN_CLIENT_ID` and `MARKETEDGE_PAPER_PLAN_AUTH`, only the planning app role and portfolio planning grant, and the budgeted runner's approved Foundry configuration. No execution ID or secrets.
   * Executor: dedicated `MARKETEDGE_PAPER_EXEC_CLIENT_ID` and `MARKETEDGE_PAPER_EXEC_AUTH`, only the execution app role and portfolio execution grant, and configured fresh-candle access. No planner ID, model secret or bot token.
   * Configure secrets through the process secret store. System-assigned identity fallback and a portfolio grant combining plan and execute are not supported for these workers. No installer here provisions accounts, grants, paid tickets, model endpoints or credentials.
3. Before enabling, inspect the binding with `marketedge-swing-shadow paper-schedule-worker planner --status` or `... executor --status` in its respective environment. This only reads that portfolio/lane; it cannot change settings or spend a budget. A 401/403/404 is a failed binding, not permission to use another identity.
4. Once approved, the signed-in portfolio owner enables **Scheduled paper runs** in portfolio settings, separately from notifications. Set `MARKETEDGE_PAPER_SCHEDULE_WORKER=1` in each worker environment, then launch the commands below (one per process). Use your service manager to keep those exact commands running under the isolated identities. **These commands are installation instructions, not automatically installed tasks.**

   ```text
   marketedge-swing-shadow paper-schedule-worker planner
   marketedge-swing-shadow paper-schedule-worker executor
   ```

`--once` checks and **runs a due job**; it is not a dry run. `--status` is read-only. No unattended path calls an assistant, changes an approval policy, invokes force preview or adds an interactive grant.

## Windows and recovery

The API derives windows only from the portfolio market's verified exchange rows. Morning is open +30 minutes; afternoon is close −30 minutes. Regular local slots are India 09:45/15:00, US 10:00/15:30; a US 13:00 close gives a 12:30 afternoon run. Watchlist publication is close + the owner's delay (60 minutes by default, configurable 1–240). Every window is five minutes, start inclusive/end exclusive. Holidays without verified rows have no jobs. Settings changed during an already-started window never trigger catch-up.

The worker polls every 15 seconds. The API serializes claims under the portfolio lock and commits a unique `(portfolio, verified session, slot)` **before** dispatch. A claimed job is never reassigned, even if a process crashes or loses the HTTP response. Existing planner reservations and Swing receipts supply their own downstream deduplication. No retry infers that partial paper actions or an uncertain inference charge did not happen.

Disable the owner setting to prevent new claims and invalidate outstanding scheduled API operations. Stop the foreground processes with Ctrl+C or stop their individual service units. Work already committed, or a model request already admitted/in flight, is not undone or refunded. Re-enable and restart normally for **future** opportunities; do not delete claim rows, reset budgets or convert a missed slot into a manual run. Interactive planning and explicitly requested paper actions retain their original authorizations.

## Status and contract

Owner GET/PUT `/api/portfolios/{id}/schedule`; `PUT {"enabled":true,"postCloseDelayMinutes":60,"version":0}` uses the version from the latest read. Stale writes return 409. Result: `{enabled,postCloseDelayMinutes,version,status,last,next,blockers}`. `last` contains the slot, exchange session date, UTC due/expiry, outcome, timestamps and a bounded error code; `next` is the next verified unclaimed opportunity. `blockers` reports missing dedicated planner/executor portfolio grants without revealing principals. Worker GET `/agent/schedule/planner` or `/agent/schedule/executor` under that portfolio returns only its authorized lane. No credentials, grant controls or arbitrary schedule times are returned.

The owner response also includes `recent`, the latest 20 **claimed** job attempts, newest first, in the same shape as `last`. It remains available when disabled. Inferred missed windows can appear in `last`, not in `recent`. Worker responses omit `recent`.

* `calendar_unavailable`: no next verified opportunity in the reported horizon. Check verified sessions; do not fabricate trading days.
* `no_worker_claim`: the host missed a window. Verify process uptime, clock, market/portfolio binding and app grant.
* `worker_interrupted_or_unconfirmed`: the claim expired or settings changed before confirmation. Inspect actual paper receipts or budget history, then resume at the next window.
* `market_data_unavailable` / `swing_blocked`: inspect the bound portfolio's candle source, authorization and paper activity. Some other actions may have committed; do not repeat the run.
* `budget_blocked` / `provider_unavailable` / `planner_blocked`: check the planning grant, existing reservation, provider configuration, eligible next-session evidence and calendar. Never automatically force a preview or reset the reservation.

**Offline verification:** `cargo test --locked --offline --bin marketedge-swing-shadow schedule::` runs the worker against a mock clock/API/runner. `SwingScheduleSqlTests` uses only a newly provisioned `MarketEdge_PortfolioSmoke_*` local SQL fixture with `MARKETEDGE_PORTFOLIO_TEST_DATABASE` explicitly set. Neither test sends Telegram messages, runs a real paid inference or activates a service.
