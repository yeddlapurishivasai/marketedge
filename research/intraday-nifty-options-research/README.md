# Intraday NIFTY options research: handoff

**Decision:** keep GPT-6.3 Astra as the final approve/reject step for **both** EMA
pullbacks and confirmed chart breaks. The mechanical run is a comparison, not the
chosen portfolio. Do not switch to EMA-only AI, a confidence cutoff, or autonomous
AI trading. No integration, scheduler, portfolio, database change or live order
is part of this folder.

The intended portfolio buys an ATM NIFTY CE or PE in India. **What was actually
tested is the NIFTY 50 spot signal and exit path in gross index points.** This is
not an option pricing engine. It does not choose an expiry, send orders, compute
INR returns, or model spreads, fees, time decay, slippage or approval latency.

## Start here in the next session

1. Run the synthetic tests below. Review [strategy.py](strategy.py) for
   `signals` -> `snapshot` -> `replay` -> `settle`. These are the strategy
   boundaries to port, not the old experiments or saved CSVs.
2. Read [the NSE-R5 instructions](astra-review/agents/nifty-signoff-r5.agent.md),
   [the NSE-R4 instructions](astra-review/agents/nifty-signoff-r4.agent.md),
   [the NSE-R2 instructions](astra-review/agents/nifty-signoff-r2.agent.md),
   [the original NSE-R1 instructions](astra-review/agents/nifty-signoff.agent.md)
   and [astra.py](astra.py) for the exact prompt, response contract, isolation,
   validation, receipts and budget. [plugin.json](astra-review/plugin.json) is
   the local CLI plugin manifest, not a market data file.
3. [replay.py](replay.py) reads an external minute feed and runs either a
   mechanical control or a paired replay. [patterns.py](patterns.py) is the
   deterministic candle and chart detector. No other scripts from the temporary
   research workspace are needed. [test_workflow.py](test_workflow.py) uses
   synthetic bars and a mocked reviewer.
4. Before implementing, resolve the timing and option execution questions in
   [MarketEdge integration](#marketedge-integration). Keep AI off the exit path.

## Trading rules

New NIFTY runs use **NSE-R5**, a 10-point displacement, **3-point EMA
near-touch** and **fixed 50-point individual target**. The daily profit lock remains +100.
Use `--exact-ema --legacy-2r` for the original NSE-R1 audits or `--legacy-floor`
for NSE-R2 (the greater of 60 and 2R). Use `--legacy-fixed` for NSE-R4
(fixed 50, repeated touches). Use a separate cache per review policy.

All times are IST. A candle timestamp is its **start**. For a 09:30 decision,
the last known minute is 09:29-09:30. A breakout's 09:30 open is not in the
review prompt. Index `n` counts completed minutes from 09:15.

| Component | Contract |
|---|---|
| Direction | Last completed 5m close above the session proxy: CALL. Below: PUT. Equal: no entry. The proxy is the running unweighted mean of completed 5m `(high + low + close) / 3`, reset daily. Spot has no traded volume; this is **not true VWAP**. |
| EMA first return | 09:30 through 13:00, 5m closes only. EMA9 > EMA21 > EMA40 for CALL, reversed for PUT. One aligned candle entirely beyond the 3-point EMA9 band and closing at least 10 points away arms both levels. First contact within 3 points inclusive consumes each level even if blocked or rejected. EMA21 contact consumes EMA9 too. Previous and current closes must respect the selected EMA and the proxy. No candle color requirement. Losing alignment resets readiness. |
| Session average | Same alignment and timing. Arm independently after a full candle clear of the proxy and a close at least 10 points away. First contact must be exact, with both closes on the trend side. Alternatively allow a reclaim or failed reclaim from a prior close at least 10 points on the opposite side. Require a directional body at least 25% of range and close in the outer third in the trade direction. No early EMA21 exception. |
| EMA and average entry and stop | Standalone research fills at that 5m close. Stop 2 points beyond the session proxy in the adverse direction. No 25-point cap on these setups. The worker instead waits for an executable post-approval price. |
| Confirmed break | 09:30 through 13:30. CALL: triple bottom or falling wedge. PUT: triple top or double top. Require a fresh 1m closing break, not just a wick. Only double top also needs a bearish candle pattern at the break or within the following two minutes with uninterrupted PUT bias. Use the actual confirmation time. |
| Break entry and stop | Reference the completed signal candle. Stop 2 points below its low for CALL or above its high for PUT. At both the signal close and the next 1m open require correct proxy side, intact anchor and planned risk at most 25 points. Fill at that open only if valid; recompute the target from the fill. |
| Conflicts | Earliest eligible signal wins. Priority: confirmed break, EMA21, session average, EMA9. Never backfill after a veto or invalid breakout open. One open position. No EMA or average entry at a close already used to exit; a subsequent breakout open is allowed. |
| Limits | Five **filled** entries per day, not five reviews. On a veto stay flat, keep the slot and scan later signals. Do not just filter a precomputed mechanical trade list. |
| Protection | Individual SL, shared daily **-50 loss** and **+100 profit** all trigger **on touch**, never wait for a candle close. Daily P&L is realized points plus current open points. Exit and lock the day on either daily threshold. |
| Individual target | `entry + direction * 50` in index points. The stop does not move. Exit on the first qualifying 5m close for EMA or average, or 1m close for a break, even if that close is beyond the target. No trailing, partial exit, 50-minute timeout or sweep rule. Force flat at 15:10. |

The detector uses strict pivots with two completed bars on each side. A matching
candlestick by itself is **not** a signal. Shape tolerances are based on the
median range of the preceding 14 minutes, excluding the signal minute.

For a position with direction `d` (+1 CALL, -1 PUT), fill `E` and earlier
realized net `P`, the shared loss boundary is `E - d * (50 + P)` and the
shared profit boundary is `E + d * (100 - P)`. Use the nearer protective
boundary. For each subsequent 1m bar, use its open if it gaps through a
boundary, otherwise fill at the touched level. The open has priority; if both
extremes qualify and the open is between them, assume **stop first** and flag
`ambiguous`. Touch checks precede individual profit closes. Exit timestamps
label the observed minute's end, not a known tick time. Gaps can exceed -50.

## What Astra receives

For each flat, eligible candidate, build a new snapshot using **only** completed
bars and the current AI portfolio's already-closed trades. Shift all price
levels by the same constant so the first open is 25,000. Omit the date, future
bars, next breakout open, account details, outcome and baseline decisions.
Each `history` row contains 5m OHLC, EMA9/21/40 and its five 1m OHLC bars.
`trailing_1m` contains only completed minutes beyond the last 5m close.
Include opening range, proxy, direction, pattern, stop, fixed target reference and daily
room. The stop-inside-normal-noise and already-down-25 observations are
**context, not hard blocks**.

The model may only `APPROVE` or `REJECT` the supplied side. Confidence,
market condition, entry/stop quality and reason are diagnostics. It cannot
change price levels, size, direction, portfolio rules or exits. Strictly
validate `NSE-R5` (or the selected legacy policy) and the entire schema. An invalid, missing or unverified
answer fails the research run; never fall back to approval. Research uses the
same immediate historical fills in both portfolios to isolate selection
quality. These are not achievable timing guarantees.

## Run without MarketEdge

Python 3.12, standard library only. From the repository root in PowerShell:

```powershell
Set-Location .\research\intraday-nifty-options-research
python -B -m unittest -v test_workflow
python -B .\replay.py --help
```

**No candles, response caches, credentials or reports are included.** Supply
an authorized NIFTY 50 spot one-minute CSV sorted strictly by `start_ist` with
columns `start_ist,open,high,low,close`. Use ISO timestamps with `+05:30`,
minute-aligned, decimal prices, and one symbol. Include earlier regular days
for EMA warm-up: at least 40 prior completed five-minute closes, ideally the
same full preceding history as the research run. The first EMA value is the
period SMA; update with `2 / (period + 1)` and carry between sessions.

The runner builds five-minute bars from the minutes. It reports and excludes
short/incomplete days (375 regular starts, 09:15 through 15:29); duplicates,
out-of-order bars and invalid OHLC fail validation. It cannot detect a wholly
absent trading day without an exchange calendar. Check session counts. The
original research used public Upstox historical spot candles; use your own
permitted feed and don't add it to Git.

```powershell
# Example external workspace. Replace these paths as needed.
$root = 'C:\Temp\NiftyKiteReplay'
$candles = Join-Path $root 'nifty50-1m-ohlc-202212-20261218.csv'
$period = @('--candles', $candles, '--start', '2026-11-01', '--end', '2026-11-30')

# Default: mechanical control only. No network, Copilot or billing.
python -B .\replay.py @period

# Optional: replay already recorded responses. No new inference, even on a miss.
$prior = Join-Path $root 'isolated-paper\local-signoff\evidence\astra-november'
python -B .\replay.py @period --exact-ema --legacy-2r --mode audit --cache $prior
```

The old external location is only a convenience if it still exists. For the
second pilot use `2026-12-01` through `2026-12-18` with the separate
`astra-december` cache. A cache contains `<day>/forecasts/HHMM.request.json`,
`HHMM.json` and `HHMM.usage.json`. Use trusted receipts only. An exact audit
requires matching snapshot bytes, profile, model and verification metadata.
Never bypass a mismatch. Without the external archive the original AI answers
cannot be recreated exactly; new model outputs may differ.

### Opt-in, metered AI replay

Only after explicit cost and data-sharing approval, use an authenticated
GitHub Copilot CLI with access to `gpt-6.3-astra`, the local `--plugin-dir`
and qualified `--agent` features, JSON output and session usage receipts.
The experiment used Copilot CLI 1.0.80. No broker keys or API keys go here.
The CLI runs from an empty temporary directory with a fresh session ID,
tools disabled and no repository instructions. Inspect `invoke` before porting
it to any different provider. Masking dates and shifting prices does **not**
make a proprietary feed safe to send without permission.

```powershell
# Paid example only. A new run needs its own external cache.
$cache = Join-Path $root 'new-study-cache'
python -B .\replay.py @period --mode astra --cache $cache --max-calls 100
```

The cap is cumulative across attempts in the cache, not per invocation.
Do not run two writers against one cache. A request is reserved before
inference; incomplete attempts are never silently retried. Verify spend before
resolving failures. The CLI must identify the expected agent, model, single
request, zero tools and a matching transcript. Usage is input plus output
tokens; cached input is not added twice. Metered USD = `totalNanoAiu / 10^11`
in the observed CLI receipts, not necessarily an out-of-pocket charge.

Optional `--output <new-external-directory>` writes `summary.csv`, `daily.csv`,
`trades.csv` and, if reviewed, `decisions.csv` with timing and usage. Keep
outputs outside the repo. No data downloader, database or production service
is required for this workflow.

## Reference results and limits of the evidence

Gross index points. Win = strictly positive trade. Drawdown = largest drop
from a running peak of cumulative closed points starting at zero.

| Period | Portfolio | Trades | Wins | Win rate | Points | Max drawdown |
|---|---|---:|---:|---:|---:|---:|
| Nov 2026, 19 sessions | Mechanical | 51 | 19 | 37.25% | 222.80 | 225.37 |
| Nov 2026 | Astra | 35 | 16 | 45.71% | 230.29 | 181.84 |
| Dec 1-18 2026, 14 sessions | Mechanical | 32 | 11 | 34.38% | 129.89 | 115.59 |
| Dec 1-18 2026 | Astra | 23 | 11 | 47.83% | 275.32 | 100.00 |
| Both periods | Mechanical | 83 | 30 | 36.14% | 352.69 | 225.37 |
| Both periods | Astra | 58 | 27 | 46.55% | 505.61 | 181.84 |

The packaged replay matched 162 historical prompt hashes and all 141 rows
across the two mechanical and two AI ledgers in offline validation. November:
95 reviews, 816,060 tokens, $7.685592 metered, median 9.18 s. December:
67 reviews, 535,675 tokens, $5.021090 metered, median 9.48 s. Together:
1,351,735 tokens, $12.706682. These are historical observations, not budgets.

Most of the combined improvement disappears without one day's 150-point
relative gain. November was also part of earlier strategy research, not an
untouched holdout. The historical four-year **mechanical** benchmark was
+4,987.48 points, 31.62% wins and 727.50 drawdown on 981 sessions, not a
four-year AI result. It used separately archived five-minute EMA bars and
warm-up data; expect differences on other histories. The alternative 4R
anticipation, trailing stops, +150 profit limit and standalone ML filters
were experiments, not the selected workflow.

## MarketEdge integration

This is context for the next session, **not** a deployment instruction.

- Use a dedicated opt-in India paper portfolio. Review
  [PortfolioService](../../src/MarketEdge.Api/Services/PortfolioService.cs),
  [Core.sql](../../src/MarketEdge.Database/Tables/portfolio/Core.sql) and
  [ManualPaperRun](../../src/MarketEdge.Api/Services/ManualPaperRun.cs).
  `index_derivatives_intraday` exists, but enablement is restricted to
  `long_swing`. Add an isolated dispatch and authorization path, not a global
  relaxation. Schema changes belong in the SQL project/DACPAC, not EF migrations.
- Use [OptionChainService](../../src/MarketEdge.Api/Services/OptionChainService.cs)
  for contract/quote context. Decide expiry, ATM rounding, sizing and quote
  freshness explicitly. Lock the actual strike, expiry, CE/PE, instrument ID and
  lot multiplier on entry. Never switch to a new ATM at exit. Book premium
  fills separately from NIFTY signal levels; use executable quotes and fees,
  not `spot points * lot size`. See [SimulatedPositions](../../src/MarketEdge.Api/Services/SimulatedPositions.cs)
  and [PaperPositions.sql](../../src/MarketEdge.Database/Tables/portfolio/PaperPositions.sql).
- The [current paper schedule](../../docs/unattended-paper-schedule.md) wakes
  every five minutes. That is not enough for 1m signals or intraminute SLs.
  Design a verified IST session calendar, fresh price-event monitoring and
  independent exit protection. Do not wait for AI, the next bar, or a new
  scheduled tick to protect an open position. Never allow duplicate workers.
- Persist position/contract, session net, entry count, last processed event,
  pending review, prompt version, decisions and pending exits. Recheck state
  under lock after approval and deduplicate retries using the existing
  [tick conventions](../../src/MarketEdge.Database/Tables/portfolio/Ticks.sql).
  Reject stale decisions; never backdate fills. Budget and time out inference,
  model latency explicitly and compare against a delayed mechanical control.
  Missing exit quotes require reconciliation, not fictional fills.
- Validate on new sessions with matched option quotes and costs before enabling
  any paper schedule. No live broker trading was requested.
