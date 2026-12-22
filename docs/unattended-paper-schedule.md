# Running paper portfolios

The Long Swing instructions below do not apply to [Intraday Options Scalping](#intraday-options-scalping).

The current scheduler is **MarketEdge.Portfolios.Worker**. Configure it using the
[deployment guide](../deploy/DEPLOYMENT.md#paper-portfolio-worker). Leave the old
Claw cron jobs, agents and Telegram transport off. Existing positions, history
and pending watchlists stay with their portfolio. Saving the new setup, not an
old Claw opt-in, activates the defaults below.

1. In **Models**, add a shared Azure Foundry HTTPS `/openai/v1/responses` endpoint,
   deployment and key. Supply the underlying Responses model for a custom alias.
   Check the actual uncached input and output prices per million tokens and the
   supported token limits. Do not assume that another deployment costs the same.
   Keys are write-only; changing the endpoint requires a fresh key.
   For GPT-6.3 Astra, use `gpt-6.3-astra` as the deployment or as the base model
   for a custom deployment name. The worker conservatively budgets one token per
   UTF-8 byte for Astra text and limits inputs to the short-context tier. At
   $8/$40 per million input/output tokens, the default $0.15 review budget can
   block a two-pass review. Saving a model never raises a portfolio's budget.
2. Open a Long Swing **Paper Portfolio → Settings**. For India, select a connected
   read-only account from [Broker Login](broker-login.md). US uses Yahoo. Choose a
   model, review budget (USD 0.15 by default) and optionally
   [Telegram topics](telegram-paper-portfolios.md).
3. **Auto-start at market open** defaults on. Saving during an open session also
   starts that session unless you explicitly stopped it. **Start today** begins
   with the next completed five-minute candle. **Stop today** stops entries,
   exits **and stop-loss checks** until explicitly restarted or the next session;
   it does not sell positions or change tomorrow's setting. Disabling auto-start
   alone doesn't stop a running session. Both buttons require a verified open
   market. Missed candles are never backfilled.
4. **Run nightly** is independent and defaults on when model and budget are saved.
   Set the IST time per portfolio: India defaults to 22:00 on the trading day;
   US to 05:00 the following day. A missed review can run once before the next
   verified open. **Run now** works from close until the next open even with
   recurrence disabled. If you have unsaved changes, **Save & run now** saves
   all settings and requests the review in one transaction. A broker login is
   needed for India daily prices, not for a watchlist review.
   Both modes use the latest completed market data. No exchange calendar or
   manual sync is needed. The worker checks the first five-minute candle for
   NIFTY 50 (09:15-09:20 IST) or the S&P 500 (09:30-09:35 Eastern).
   Without that day's candle, trading stays off. The worker retries delayed
   quotes. A holiday does not expire a setup or trigger another paid review.
   New setups stay eligible for ten trading sessions, including the first.
   Until the tenth trading day is known, Watchlist and Telegram show the lifetime
   instead of guessing an expiry. Existing fixed expiry dates are preserved.
   **Run now** remains in Settings after completion. To repeat a completed,
   stopped or failed review for the same close, confirm the **force rerun**
   prompt. This starts a separate budgeted review with the selected model.
   A successful rerun publishes a fresh plan, reviews existing setups without
   resetting their lifetimes and sends an update to the selected Telegram
   topics. Canceling the prompt saves nothing and queues no work. **Nightly
   run history** lists manual and scheduled reviews, including queued and
   in-progress jobs with a stop control. The timestamp is the latest job
   transition in IST. Completed rows show Telegram delivery when applicable.
   Open the Watchlist tab for the selections. Replays and automatic schedules
   never buy an additional review for the same close. Each confirmed rerun has
   its own ceiling covering both screening and pending/chart review,
   based on configured pricing; it is not a provider billing statement.
5. **Portfolios** shows all your portfolios in the selected market. While the
   page is visible a single status request refreshes the board every three seconds.
   Daily simulation stays **Running** between checks and shows the next check.
   Watchlist reviews show **Queued**, **Running** with progress, or the final
   outcome. An offline worker does not count as running. **Stop review** stops
   only that portfolio's queued or running review for this session, without
   disabling recurrence. Already submitted model requests may still be billed;
   the stopped worker cannot publish a new watchlist or queue its notification.
   Stopping does not undo already recorded changes. **Stop today** is separate.
6. Check **Activity** for entries, exits and SL changes by exchange date. Expand
   a day for cash movements, watchlist changes and diagnostics. Without a valid
   plan, active checks still manage holdings with eligible prices; they don't
   generate intraday picks. Multiple active portfolios evaluate independently.

The signed-in owner uses `GET/PUT /api/portfolios/{id}/schedule` for settings and
`POST` to `daily/start`, `daily/stop` or `watchlist/run` under that portfolio with
`{"version": ...}` from `settings.version`. `watchlist/run` optionally accepts
the full edited `settings` with the same version. Send `targetSession` from
`reviewWindow` to reject a changed target. This is the earliest eligible date;
the first actual market open determines the trading day. A queued review is not a completed
review. A forced request must include `targetSession` and `forceAttempt`, the
next attempt number for that session (`1` after the original `0`). Reuse the
same number if a request outcome is unclear; do not increment automatically.
Stale or overlapping runs cannot start another paid call. Refresh on a version
conflict. The worker reads SQL directly.
`GET /api/portfolios/monitor?market=india` (or `us`) returns the owner's live
status and counts. `GET /api/portfolios/{id}/watchlist/runs` returns ten reviews
per page. Pass the opaque `nextBefore` cursor as `before` to read older runs,
including other attempts for the same close. Use the returned review ID in
`POST /api/portfolios/{id}/watchlist/{jobId}/stop`. Repeating a stop for the
same job is safe. A completed review cannot be canceled.

## Intraday Options Scalping

Open **NIFTY Intraday Options Scalping** in India or **QQQ Intraday Options
Scalping** in the US, alongside Swing. Portfolios are provisioned by development
only. This does not convert **Index Derivatives Intraday** positions. Enable the
[scalping worker and schema](../deploy/DEPLOYMENT.md#intraday-scalping-upgrade)
first. Do not enable inference or market-data capture until the relevant data
permissions and costs have been reviewed.

1. In **Settings**, select an enabled entry reviewer from **Models**. New
   portfolios preselect GPT-6.3 Astra if available, including deployment aliases.
   Unavailable models cannot be selected. There is no silent model fallback.
   Enter a daily USD ceiling and choose whether to auto-start. The worker
   reserves the worst-case charge before each model request. An unresolved
   request stays charged against the cap and is not automatically retried.
   This is a budget reservation, not proof of billing. A failed review
   cannot approve a trade. The timeline records the HTTP status when
   available, or a transport/timeout category, without provider response
   bodies, credentials or request URLs.
2. **India** requires positive paper capital, whole lots (default one), and an
   explicit connected [read account](broker-login.md). A NIFTY 50 signal buys
   the nearest listed ATM CE or PE, including expiry day, rounding exact strike
   ties upward. The same instrument, lot size and quantity are used at exit.
   Quotes older than three seconds are ineligible. Sahi index freshness is
   receipt-based; initial reconnect snapshots do not count.
3. **US** uses completed regular-session QQQ one-minute bars. When configured,
   Alpaca is primary and Yahoo is an optional fallback. No cash, option
   prices, US trading connection or dollar returns. Bar touches become observable only on
   completion. A first full minute after approval is modeled at its open when
   that bar arrives. This is experimental, not evidence of executable fills.
4. Select optional verified [Telegram topics](telegram-paper-portfolios.md).
   Use the daily page to control the session. The worker uses the exchange
   clock and market feed, not a browser timer. Monitor **Activity** for
   reviews, skips, delivery, cash, coverage and interrupted sessions.

**QQQ market data.** Alpaca is a server-configured, read-only market data
source, not an India Broker Login account. See [deployment settings](../deploy/DEPLOYMENT.md#qqq-minute-data).
The default Alpaca IEX feed covers one exchange, not the consolidated SIP
tape, so prices and signals can differ between feeds. The worker checks the
prior regular session and each completed minute from the open. It switches
to Yahoo only when permitted and the Alpaca request cannot be verified.
It does not patch a missing bar using another provider inside that response.
Previously processed candles stay unchanged. The daily timeline records
the first source and changes, including fallback reasons, without a Telegram
message on every switch.

Live QQQ polling starts two seconds after the minute closes. During the
existing 30-second entry window the worker retries transient verification
failures before reporting a feed problem. A late bar can still be processed
for history and exits but cannot authorize a backdated trade.

**Pause entries** blocks new entries but keeps monitoring, protective exits
and square-off active. You can resume while the session is eligible.

**Stop session** requires confirmation and applies only to today's daily
paper run, even if paused or locked. It cancels pending entries and prevents
automatic restarts that day. It does not disable auto-start on subsequent trading
days or send real broker orders. A review already sent may still cost money.

- **Stopping** means the command is saved, not that a position has closed.
  The worker finishes a flat run without waiting for a quote. Otherwise
  protective exits remain active until the worker records the exit.
- NIFTY uses a fresh spot tick and, for a funded paper option, a fresh bid
  with enough depth for the original contract. QQQ uses a verified minute
  close after the request, not a prior or unfinished candle. Missing data
  or an offline worker can delay the exit. Check the status and warnings.
- **Stopped** means monitoring has ended. Check the exit, any unresolved
  settlement and the session summary.

**Restart session** is an explicit same-day action after a confirmed owner
stop. It resumes the original paper run, not a new trading day. While
**Restarting**, the worker must reclaim that run; **Stop session** can cancel
the request. The worker loads missed candles for indicators only. No missed
entries are reviewed or traded. New QQQ minutes use the configured Alpaca
feed with Yahoo fallback when allowed. Existing candles and the original
strategy, opening price, P&L, fills, limits and review spending stay intact.

Restart requires the original account, model, lots, review budget and paper
cash balance. It cannot reopen an active, stopping, completed or failed run,
override an unresolved exit, feed safety lock, daily risk or five-entry limit,
or start at or after square-off. Each restart is recorded in the timeline.
Recorded playback continues across intermediate stops without reissuing
previous daily notifications or changing the paper ledger.

**NIFTY feed recovery.** No entry is eligible before the first fresh spot
quote. The startup warning allows 15 seconds for initial subscriptions;
the three-second quote freshness rule does not change. After startup, a
spot gap cancels pending entries. The socket retries transient disconnects
and timeouts up to three times on the same account. The first fresh quote
resumes exit checks. If a position was open during a gap, new entries stay
locked for the rest of the session, even after a normal stop or exit. Check
the alert and recovery timestamps against broker history. Recovery does not
prove that no protective level was crossed while observations were missing.

The setups are an aligned EMA first return, a session-average bounce or
rejection, and a confirmed chart break. Each requires a valid approval within
30 seconds of signal close. No
model participates in exits. NIFTY looks for setups from 09:30 IST through
13:00 (EMA and average) or 13:30 (breaks); QQQ from 09:45 ET through 13:15 or 13:45.
Only one underlying position may be open. Five entries maximum per session.
Trade stops and daily loss/profit thresholds are on touch; the individual target requires a
five-minute close for EMA and average or a one-minute close for breaks. Square-off is
20 minutes before close. NIFTY uses a two-point stop offset, 25-point breakout
risk ceiling, and -50/+100 daily points including open P&L. QQQ scales the
stop offset and breakout risk ceiling by the opening price divided by 25,000.

New QQQ paper sessions and candle simulations use **-0.30% / +0.90% of
the session open** as daily limits. Round each independently to the nearest
0.01 QQQ point, with ties away from zero. At 664.88 this is -1.99 / +5.98
points. The 1:3 ratio applies to daily limits, not individual trades: QQQ
keeps its technical stops and 2R targets. The reviewer sees the remaining
room on both sides. Restarts and recorded replays retain the original
limits, including older -0.40% / +0.40% and -0.20% / +0.40% recordings.
Reusing a review still requires matching inputs.

New NIFTY paper trades and candle simulations target **50 NIFTY points per
trade** from the actual fill. Add 50 for CALL and subtract 50 for PUT,
regardless of stop distance. The EMA stop remains two points beyond the
session average, without a 30-point cap. Breakout stops are unchanged.
This is not a premium target or a daily profit lock. A qualifying candle
can close beyond the target. A +50 trade leaves entries open unless another
limit applies; the daily limits remain -50/+100 on touch. QQQ stays at 2R.

New daily runs and historical candle simulations use **NSE-R5 / QQQ-R2**:

- A completed five-minute candle must be entirely outside the EMA9 touch
  band and close at least **10 NIFTY points** away in the trend direction.
  QQQ uses `10 x session open / 25,000`, rounded to cents (0.27 at 665).
  NIFTY accepts EMA near-touches up to 3 points inclusive; QQQ requires contact.
- Count only the first return to each level. A touch consumes the opportunity
  even if the signal is blocked, fails confirmation or is rejected. Reaching
  EMA21 supersedes EMA9; it never replaces an open position. A fresh departure
  is needed to reset the levels. Losing the EMA9/21/40 trend order resets readiness.
- The session average is the unweighted running mean of completed five-minute
  `(high + low + close) / 3`, not volume-weighted VWAP. It uses its own clean
  departure and requires exact contact. A reclaim or failed reclaim can also
  qualify from a prior close at least the displacement on the opposite side.
  Either requires a directional body at least 25% of the range and a close
  in the top third for CALL or bottom third for PUT. Ordinary EMA returns
  do not require that candle shape. No early EMA21 trade against the average.
- Priority at a shared close: confirmed break, EMA21, average, EMA9. EMA and
  average stops remain beyond the session average. A five-minute exit close
  cannot also trigger a new EMA or average entry.

Checkpoints and recorded daily replays retain their original detector, tolerance,
review policy and exits (including NSE-R1, NSE-R2, NSE-R4 and QQQ-R1).
Completed simulations retain their events. A different review policy requires
matching receipts or a separately authorized simulation budget.

India shows separate results: directional **index points** and **INR option
P&L**. Buy at the ask, sell at the bid, using sufficient depth for every unit.
Gross = (bid at exit - ask at entry) x lots x lot size for either long option.
Estimated net uses the standard [Sahi](https://www.sahi.com/pricing) or
[Zerodha](https://zerodha.com/charges/) NFO schedule, version 2026-11,
starting November 13. Estimates are per order and exclude offers, negotiated
terms and contract-note rounding. Unknown charges leave net unavailable.
Insufficient cash or a missing entry quote means points only. Missing exit
evidence leaves the premium debit reserved, not a zero-price sale. Do not
replace it with a later price. Remaining cash can fund subsequent signals.
Check the priced/total count before interpreting partial INR results.

### Rehearsing a trading day

In **Simulation** choose a completed exchange date. The portfolio worker starts
a separate job using the daily session loop. It advances the market clock on
each recorded observation or historical minute and waits at a qualifying
setup for the selected model's decision before processing later candles.
There is no need to start the current day's portfolio. NIFTY warms the EMAs
with five preceding regular sessions when available; QQQ uses the previous
regular session. A recorded day reuses its original inputs and warm-up.
India then reads only the signed-in owner's **Use for data** default. Recorded
playback and QQQ do not need this login. Provider availability, especially
Yahoo's minute history, limits usable dates. Missing history is not a flat day.
For QQQ, non-recorded simulations use the same Alpaca-first policy as the
daily feed. Recorded replay makes no fresh provider requests. The worker
checks both regular sessions and ignores extra Yahoo
snapshots outside the requested minutes. A full day has 390 candles starting
at 09:30 through 15:59 ET, not a 16:00 candle. Early closes use the verified
shorter window. Missing or duplicate minutes within either session still
block the replay.
When history loading fails, the run stays in the list with its error. You
can start a new simulation without deleting the failed run. A queued or
running simulation still blocks another submission for the same portfolio.

The timeline shows the setup and reference levels before the decision, whether
the review was fresh or recorded, and any resulting skip, entry or exit.
The worker checks every completed minute in the setup window, including
while a trade is open or entries are locked. A regular session has 241 such
checks. **Technical setups** use the same candle-only rules as the research.
Only eligible setups go to the model. The timeline explains why a setup
was not sent, separately from a model rejection or failed review. Detection
continues after a daily limit without opening trades or buying more reviews.
Older completed simulations can show recomputed setups from their recorded
candles and EMA warm-up. These do not change historical decisions, trades,
messages or charges. Different candle feeds or warm-up histories can change
the signals; changing only the model cannot.
Recorded spot interruptions are replayed alongside prices. For earlier
recordings with a gap and restart only in the event timeline, the worker
restores those alerts to the simulation copy, without modifying the paper
session or filling in missing ticks.

A candle approximation cannot reconstruct tick order, approval-time prices
or option depth. Intrabar ties take the stop first and are flagged. For an
India minute replay the worker looks up the nearest NIFTY weekly expiry for
the simulated date (Tuesday or previous regular day), the nearest 50-point
strike at entry (ties higher), and the approved CE/PE. It uses the owner's
default broker to resolve that exact contract and fetch its historical
one-minute candles, not its current premium. The entry uses the option open
of the modeled entry minute. An opening gap uses that exit minute's open;
other exits use its close, including intraminute touches whose exact time
is unknown. For an exit reported at 11:58 the closing candle starts at 11:57.
The timeline and Telegram call these **estimates**, not bid/ask fills.

The original expiry, strike, right, ID and lot size remain fixed. Missing
or expired contracts, inadequate traded volume and missing price evidence
remain unpriced; the worker never rolls to a different contract. Expired
instruments generally require a previously captured session, because
[Kite's instrument master only includes active contracts](https://kite.trade/docs/connect/v3/historical/).
Recorded daily sessions still use their original order-book evidence.
Opening an older simulation does not change its results. Run the same date
with the same model and a blank fresh-review cap to reuse verified decisions
without authorizing any new model calls.

Reuse of a review requires a matching snapshot,
policy and model version and preserves latency. The model can be overridden for
one simulation. Leave the fresh-review cap blank to avoid new paid calls; a
missing decision then blocks the run. An explicitly authorized cap is separate
from the daily portfolio. Paper cash, actual trading permissions and daily
state are never modified. Telegram delivery requires a separate per-run opt-in.

The latest ten simulations are retained per portfolio in submission order.
Opening one, stepping or changing playback speed does not rerun it. A new
confirmed run of the same date counts separately. Billing, request and
delivery safeguards survive eviction of playback data.

## Historical Claw scheduler (retired)

Everything below describes the **previous** deployment. Do not run these
instructions alongside the portfolio worker.

MarketEdge SQL owns the opt-in, verified exchange calendar, paper portfolios and run history. The **native ZeroClaw daemon** is the only clock on `market-edge-claw-01` (`MARKETEDGE_NATIVE_CRON=1`). Config → Agents → the market agent → Cron lists one watchlist job and one recurring paper job per market: two schedule definitions per market, four total when India and US are both enabled. The paper job wakes every five minutes on weekdays; the API decides whether a verified completed candle can be evaluated. The former independent dispatcher is retired; do not install parallel workers.

The [paired owner dashboard](claw-container-access.md#owner-checks-after-deployment) also supports native job management in **Automations** without granting general configuration or admin access. Pausing/deleting a job or disabling the native scheduler can stop automatic wakes. Existing agent command/tool restrictions remain in force; the portfolio's SQL opt-in gates native paper jobs.

| Workflow | Native trigger |
|---|---|
| India watchlist | 22:00 IST on each Indian trading day |
| US watchlist | 05:00 IST the morning after each US trading session |
| India paper evaluation | Every five minutes, 09:00–15:55 Asia/Kolkata, Monday–Friday |
| US paper evaluation | Every five minutes, 09:00–16:55 America/New_York, Monday–Friday |

Cron wakes can occur before the open or after an early close; those are successful no-op checks, not paper receipts. The API evaluates one completed five-minute candle per tick, never runs model inference for the check, and deduplicates by portfolio/session/candle. It accepts the final candle at the verified close for up to five minutes after close. India and US regular sessions therefore include the closing candle; a missed candle is not backfilled.

### One-time paper-trade reset

`deploy/ResetSwingPaperState.sql` is a separate data-only operation, not part of DACPAC or API deployment. It defaults to a locked preview (`@ExecuteReset = 0`). Review the per-portfolio counts and take an approved production backup before changing the flag and running it through the production SQL change process. It preserves plans and watchlist rows/statuses, settings, schedule history, original opening capital and Telegram delivery audit; it clears trade positions/fills/marks/ticks, trade ledger entries, trade activity and position commands, and detaches old position references from saved theses. Already-delivered Telegram messages cannot be recalled.

### Deploying the allocation-cap and five-minute evaluator

The allocation column uses an isolated DACPAC scope. Preview first; review the complete generated SQL and its SHA-256 before publishing with a fresh report path:

```powershell
.\deploy\deploy-database.ps1 -UseEntra -PortfolioAllocationOnly -ReportOnly -ReportPath <fresh-preview.xml>
.\deploy\deploy-database.ps1 -UseEntra -PortfolioAllocationOnly -ReportPath <fresh-publish.xml> -ApprovedScriptHash <reviewed-sha256>
.\deploy\deploy-api.ps1
.\deploy\deploy-claw.ps1
```

The publish accepts only the portfolio allocation column/check-constraint change or a no-op, rejects report alerts and partial/unrelated operations, and requires the complete generated SQL to match the reviewed hash. This is separate from the one-time paper-state reset above; neither deployment script executes that reset.

**Watchlist triggers always execute:** a scheduled wake or the dashboard's **Run** action starts the native review-and-selection workflow with a fresh invocation ID. It is not admitted only during the five-minute nightly SQL slot. The enabled native job controls automatic watchlist wakes; the SQL paper schedule opt-in is not a manual watchlist gate. Non-trading-day wakes can review the next verified session. Normal per-run model-budget, data, portfolio-binding and selection checks remain; this does not force trades or fabricate a trading session. Results and failures appear in native run history and SQL watchlist activity, not as SQL scheduled watchlist claims.

## Nightly watchlist review and selection

The native watchlist job reviews **every pending setup**, not just new scanner candidates, against the latest completed exchange-session evidence and its original entry thesis. It can retain a setup, wait for an above-ceiling retest, suspend entry, retire a setup, or explicitly report unavailable review evidence. A missing scanner hit alone does not invalidate a carried setup: its completed daily bars and original thesis are reviewed separately. Missing/stale bars or a missing original thesis require `review_unavailable`, which blocks entry without deleting or renewing the setup.

The final model response globally prioritizes retained actionable setups and new picks together. Saved `Rank`, entry trigger/ceiling, stop, quantity ceiling, thesis, setup key and first/last session remain unchanged for carried setups. `ReviewPriority` determines current execution order. Suspended and unavailable reviews are skipped even when their prices return to the entry band; `wait_for_retest` remains conditional on a fresh in-band completed candle and all existing cash, regime, risk and position limits. The review does not itself trade or continuously watch prices. Retiring a setup never closes an existing holding.

New ideas still come from the exhaustive compact first pass and up to ten chart finalists. The same maximum USD 0.15 per-invocation budget covers both model calls; a pending-only review still reserves a budget and runs the final pass. Pending reviews are never truncated to make room for new ideas. If the complete pending evidence cannot fit, the run fails explicitly without publishing a partial review or automatically buying a model retry. A completely empty universe needs no paid call.

The API validates one decision per exact saved setup and an exact, duplicate-free global priority list. Reservation, portfolio revision, evidence, session deadline and invocation fences protect submission. All decisions, priorities, new selections and the immutable review receipt commit under one portfolio lock. The receipt also stores the full ordered AI shortlist and the separately budget-limited chart-reviewed prefix, so notification formatting does not lose first-pass metadata. Replaying the exact completed submission returns its receipt; changing its payload or trying to reserve the same invocation again is rejected. Review reasons appear in Activity, the watchlist UI and a verified Telegram completion summary. Telegram failure does not roll back an already committed review and must not trigger another model call.

This workflow uses the owner-chat managed identity with a native watchlist invocation. Explicit chat/Telegram additions, unpublished previews and standalone lane workers retain their existing behavior; they do not silently acquire authority to review/rewrite pending setups.

**Schema-first rollout:** publish the DACPAC adding the watchlist review columns and `portfolio.WatchlistReviewRuns`, then deploy the matching API/UI, then the matching gateway runner. Do not start a parallel nightly worker or enable an old API against a new review runner. These repository changes do not deploy themselves or replay prior jobs.

Use the isolated database scope rather than a full-model deployment, which may contain unrelated drift:

```powershell
.\deploy\deploy-database.ps1 -UseEntra -NightlyReviewOnly -ReportOnly -ReportPath <fresh-preview.xml>
# Inspect the complete .sql next to the report; use its printed SHA-256 below.
.\deploy\deploy-database.ps1 -UseEntra -NightlyReviewOnly -ReportPath <fresh-publish.xml> -ApprovedScriptHash <reviewed-sha256>
.\deploy\deploy-api.ps1
.\deploy\deploy-claw.ps1
```

The database scope accepts only the complete seven-operation upgrade or a no-op, rejects report alerts and partial/unrelated changes, and requires the complete generated SQL to match the reviewed hash before publishing. It disables table recreation, dropping unrelated objects, seeds and pre/post-deployment scripts. Use another fresh preview afterward to verify a no-op. A gateway replacement may require browser re-pairing.

The SQL morning and afternoon windows remain open+30 / close−30 **schedule checkpoints** for claim and status reporting; they are not the paper evaluation cadence. The recurring native cron wakes every five minutes in the market's local timezone, which follows US daylight saving automatically. Cron does not skip exchange holidays or shorten itself on an early-close day; the API returns a successful no-op when no verified session/candle is available. Native catch-up is off by default; turning it on can dispatch overdue native jobs against current data, but cannot fabricate historical fills.

**Manual runs:** `Run paper trading now` in the paired gateway or linked owner Telegram, and **Run** on a native paper automation, can be requested repeatedly. The API has no manual run quota or open+30/close−30 admission gate. It selects the latest completed five-minute candle in a verified session (including the final candle during its five-minute close grace) and retains authentication, portfolio binding, paper-only execution, fresh-data/risk checks and per-candle fill idempotency. Repeating the same candle returns `already_processed`; a later completed candle can produce another evaluation. Native paper jobs still honor the portfolio's schedule opt-in; direct owner chat/Telegram commands do not require that opt-in.

Native paper calls carry the SQL schedule version read before dispatch. The API checks that the setting is still enabled at that exact version both before collecting candles and inside the locked fill transaction. Disabling or changing the schedule cannot turn a refused slot claim into an unfenced automatic evaluation. Direct owner chat/Telegram paper commands omit this native guard and remain usable when unattended scheduling is off.

### India paper candle fallback

India paper runs first use the owner's [selected Zerodha or Sahi session](broker-login.md). Without an explicit fallback opt-in, an expired or unavailable session blocks both scheduled slots. After owner approval, set the API App Service setting `Portfolios__AllowYahooFills=true` to allow the existing Yahoo completed five-minute candle adapter when the broker requires login, denies quote access, or is unavailable. This setting also permits Yahoo paper marks for US portfolios; it does not place broker orders or change the owner's broker session.

```powershell
az webapp config appsettings set --resource-group market-edge-dr-rg-01 --name market-edge-dr-api-01 --settings Portfolios__AllowYahooFills=true --output none
```

The fallback still requires the exact completed candle, valid prices, the verified session and normal paper risk checks. Missing or unverifiable Yahoo data remains a failure, not a stale-price fill. Do not replay a failed claimed slot after changing the setting; inspect receipts and let the next normal trigger run.

**Paper completion and Telegram:** a native paper run delivers its committed outbox summary through the API's existing encrypted bot credential; it does not require the retired standalone Telegram listener. This honors the enabled, verified topic and **trade notifications** setting, including summaries of no-action runs. Saving an outbound-only topic does not enable scheduled notifications. Multipart summaries retain their committed snapshot and delivery IDs; replays never resend confirmed or uncertain parts. Changes to the bot or topic cancel the old destination rather than rerouting portfolio data.

Native paper run history includes the JSON receipt on stdout, with `telegram.status` and `telegram.sent`. `claw schedule: Us morning succeeded` describes the paper evaluation only, not a Telegram acknowledgement. `telegram.sent: true` confirms all message parts. Disabled notifications are reported explicitly without changing execution success. Unconfirmed delivery makes the native command report an error **after** recording a successful paper evaluation; inspect Telegram deliveries and Activity, and retry only the message, never the paper tick to recover a missing notification. Old receipts without delivery metadata remain unconfirmed and are not rebroadcast automatically.

For an explicit message-only recovery, the bound gateway may call
`POST /api/portfolios/{id}/agent/paper-notifications/{runId}/deliver` without inputs.
This sends only the existing saved snapshot through its original verified binding.
It does not rerun paper evaluation, renew model budget or change a stored trading receipt.
Already-sent or uncertain parts are never resent automatically.

In either paired market chat, `Dry run schedule` **only reads** the upcoming verified SQL windows: it does not claim, call Foundry, trade, or send Telegram, and is not a preview of edited native cron expressions. The signed-in owner's **Settings → Unattended Swing schedule** shows claimed verified-window attempts separately. Native paper runs outside those windows are recorded in native run history and SQL paper receipts, not as scheduled slot claims. Disabling a book prevents native paper dispatches and new claims; it does not block direct manual commands. The gateway uses its existing API managed identity and Foundry credential; pairing and Telegram are not scheduler credentials.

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
* `market_data_unavailable`: inspect the bound portfolio's candle source and paper activity. Native stderr preserves the API status and an allowlisted reason, such as `relogin-required`, `quote-permission-denied`, `no_fresh_candles` or `yahoo_candle_unavailable`. Renew the owner's selected broker session or use the explicitly approved fallback above. Some other actions may have committed; do not repeat the run.
* `auth_unavailable` / `api_unavailable` / `invalid_receipt` / `swing_blocked`: inspect the native stderr diagnostic, workload authorization and API health. Unknown API response bodies are not printed. These remain failures and are never automatically retried.
* `budget_blocked` / `provider_unavailable` / `planner_blocked`: check the planning grant, existing reservation, provider configuration, eligible next-session evidence and calendar. Never automatically force a preview or reset the reservation.

**Offline verification:** `cargo test --locked --offline --bin marketedge-swing-shadow schedule::` runs the worker against a mock clock/API/runner. `SwingScheduleSqlTests` uses only a newly provisioned `MarketEdge_PortfolioSmoke_*` local SQL fixture with `MARKETEDGE_PORTFOLIO_TEST_DATABASE` explicitly set. Neither test sends Telegram messages, runs a real paid inference or activates a service.
