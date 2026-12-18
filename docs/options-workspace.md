# NIFTY50 / SENSEX options workspace

The India-only workspace at `/india/options` has shared Zerodha controls and a
NIFTY50/SENSEX selector above **Market Data** (default) and **AI Analysis**.
The financial-quarter dropdown changes only the browsed Fundamentals section.
No broker or inference request runs on page load, tab or index changes, or
history reads. The former strategy tabs are not mounted; their existing
backend services and records remain separate.

## Support, resistance and market context

**Refresh levels & market data** fetches without invoking Foundry.
`POST /api/india/options/chain/refresh?indexCode=NIFTY50`
uses the signed-in user's existing Zerodha connection and returns a single
`no-store` response. The API reads index and calendar reference data and fetches
spot, instruments, open interest (OI), historical candles, India VIX and crude oil directly from Kite.
Each new analysis also performs its own capture. Only the last successful
summary for each index stays in page memory, including when inference fails.
**View Technicals** on either tab opens the latest Zerodha calculations above
the P/E chart without making another request. A failed capture keeps the previous
timestamped calculations collapsed and marked as previous, never an input
for another forecast. Disconnect, login change or leaving the page clears them.
There is no polling, broker capture job, scheduled level refresh or browser
storage. The former snapshot table is not used. Fundamentals and P/E schedules
are independent and unchanged.

- **OI support and resistance:** highest positive put OI strictly below spot
  and highest positive call OI strictly above spot, without chart confirmation.
- **OI peaks:** highest positive call and put OI across all strikes, including
  at-the-money and in-the-money contracts. Show both strike and quantity.
  Equal OI is resolved by lower strike. Both OI groups use the selected expiry:
  nearest two weekly cycles and front three monthly expiries, with overlaps shown once.
- **Chart levels:** separate support and resistance for 5-minute, daily and
  weekly candles, independent of option expiry and OI. For each timeframe use
  up to 60 completed bars. Take the closest price below and above spot among
  confirmed five-bar swing highs/lows, the previous bar's high, low and pivot
  S1/R1, and extremes of the last 20 bars when available.

Five-minute history covers 45 calendar days, plus up to 99 earlier days for
live runs of more than 12 sessions. Daily history covers 550
days and also supplies Monday-based weekly OHLC aggregates. Exclude unfinished
five-minute bars, today's daily bar before verified close plus 15 minutes, and
the current week unless all remaining dates are confirmed closed. Data gaps
remain visible; missing options do not prevent chart results and missing chart
data does not prevent OI results. Spot is required; after hours use a verified
last-session reference rather than presenting an old quote as live. The API
rechecks the login before returning any result.

During trading a spot quote must be from the current session and at most 30
seconds old. Outside trading hours, if the quote is not within 15 minutes of
the verified last close, use the completed Zerodha daily candle for **that exact
session** when available. Display the session close time, not a live observation
time. Otherwise a dated post-close update from the same IST trading date up to
the request cutoff may support planning, not a closing print. OI may include
these dated updates; derivative pricing still requires closing-window evidence.
No previous-day substitution during trading, earlier-session candle, calendar
gap, or midnight timestamp from a different date can qualify as a closing quote.

### India VIX and MCX crude oil

The same on-demand response includes `levels.indiaVix` and `levels.crudeOil`
for either selected index. Neither depends on the selected option expiry.

- `NSE:INDIA VIX` is the NIFTY-derived annualised volatility percentage over
  approximately 30 calendar days, not a directional forecast or SENSEX-specific IV.
- The MCX instrument list supplies the nearest standard `CRUDEOIL` future
  expiring strictly after the IST request date, excluding expiry-day, mini
  and option contracts. Display the broker symbol, expiry and INR per barrel.
  No Brent, USD conversion or other data provider is substituted.
- The quote includes last price, session open/high/low, previous close and
  percentage change against that same instrument's `ohlc.close`. A change in
  VIX is a relative percentage, not the difference in volatility points.
  Missing or inconsistent session data is not estimated. An unavailable input
  does not substitute another series or erase the independently available levels.
- Each instrument carries its own exchange timestamp. Observations older than
  five minutes are dated references; future or more-than-seven-day-old quotes
  are   rejected. MCX may trade after the index closes. Its observation is checked
  against the request cutoff, not backdated to the index close. Neither crude
  nor VIX nor OI is treated as an automatic directional vote.

### Derivatives and pricing

The API batches up to 150 instruments per quote request, then re-quotes spot,
covering futures, ATM pairs and shortlisted wings together. Missing books do
not remove independent OI or chart evidence. Live books must be within 30
seconds of cutoff and five seconds of spot, with sufficiently recent trades,
positive volume/OI, valid ticks and at least one lot on both sides. Maximum
relative spread is 20% for options and 0.2% for futures. Verified last-session
references, including eligible dated trades, are for planning, not fills.

ATM is the paired strike nearest the matching-expiry future or liquid parity
forward `K + (CE - PE) exp(rT)`; a spot fallback is labelled. A covering
monthly future is **not** a weekly forward. ATM premiums, CE minus PE, sum,
futures basis and wing price differences are in points. The IV solver checks
European bounds and uses spot Black-Scholes-Merton, continuous rates, ACT/365.
Delta and gamma are per spot point, theta per calendar day, vega and rho per
volatility/rate percentage point. Leg Greeks are per unit; signed net Greeks
are per lot. The implied move is `spot * mean ATM IV fraction * sqrt(T)`,
not the straddle premium or a probability guarantee. Matched 25-delta put
minus call IV (volatility points) and premium skew interpolate nearby OTM
observations without extrapolation. Separate ATM IVs show the term structure.

## On-demand AI Analysis

`POST /api/india/options/analysis` accepts `indexCode`, `slot`, a fresh UUID
`requestId` and optionally the displayed `expectedExpiry`. It never accepts
client quotes or prompts. W1/W2 select the nearest two active weekly cycles;
M1/M2/M3 select the front three monthly contracts. Listings and verified
exchange sessions determine dates, not assumed weekdays. A monthly replacement
can share a date with a weekly; separate weights and histories are **not**
independent evidence. A changed displayed expiry requires a fresh click.
Unknown dates, calendar gaps and session changes are never guessed away.

New successful runs compare **AI forecast** and **Calculated** side by side
for each date, including in History. Both use the same point-in-time evidence.
Foundry receives no calculated ranges, directional scores or labels, scenarios,
previous forecasts or proposed strikes. Similar answers are possible because the
underlying evidence is shared. Agreement is not independent market confirmation.

- Before/during trading the Day target is today's close. At or after close,
  weekends and holidays it is the next verified close. When it coincides with
  expiry there is **one** combined outlook; otherwise there are **two**.
  Each has a remaining-path travel range, a separate terminal close band and
  one direction versus captured spot or the verified previous session.
- For the calculated baseline, the live sample starts at the comparable five-minute interval and runs
  through the historical close and the required subsequent daily sessions.
  Match official closes by index, trading date and knowledge cutoff, using a
  disclosed same-date daily-bar proxy if missing. Never treat the last
  intraday tick as the official close. Skip unmatched intraday windows.
  Retain path extremes and the terminal close; neither implies an exit fill.
  Outside hours it starts at the preceding close, including gaps. At least
  eight windows are required, fewer than 30 are flagged. Historical intraday
  sessions without calendar hours must have a complete sequence ending at
  the matching close time. Overlapping windows are not independent trials.
- Baseline lower/upper endpoints use interpolated 20th/80th percentiles of
  path minima/maxima and terminal returns separately. Internal stress cases
  use 10th/90th percentiles and a +/-0.25 dispersion shift. Dispersion is
  half the 84th-minus-16th percentile terminal spread. Blend historical and
  matching implied width equally, then give recent 20-session annualised
  realised volatility 20% when supported. Relative scales are bounded to
  0.6-1.8; skew adjusts each side by at most 15%. Travel includes the anchor,
  its close band and all shorter travel cases. No historical accuracy or
  profitability is implied by these heuristic bands.
- W1/W2/M1/M2/M3 use **5/10/20/35/50%** nominal fundamental weights for
  expiry directional tilt only. Separate Day uses short-term evidence; a
  merged target applies the slot blend once. Coverage discounts six votes:
  matched sales, operating profit, PAT, median EPS growth (saturating at
  +/-25%), comparable growing breadth and 20-observation price versus P/E
  change. Stale or incomplete data reduces weight. Use the latest applicable
  reported quarter and as-known captures, not the quarter being browsed.
  Technical tilt blends intraday movement and distance from the recent
  5/20-session mean in ATR units. Central return is 35% bounded historical
  median plus 65% weighted tilt in dispersion units, plus scenario shift.
  Within +/-0.20 dispersion is Neutral, above Bullish, below Bearish.
  A merged Day/Expiry uses short-session technical evidence plus the slot
  blend once. Missing evidence is not a Neutral forecast. The coverage-adjusted weight
  is also guidance for Foundry, not a constraint on its resulting tilt.
- Use completed bar count, gap fill, recent 15-minute move and the last close
  versus the opening 15 minutes to flag reversals. Early forecasts are
  provisional. After inference, flag AI downside narrower than the historical
  20th percentile excursion or matching implied move, without modifying it.

### Independent stops and protected credit spreads (rules v3)

Each forecast table has one shared futures SL row: **PE <=** the lower
boundary for a short put and **CE >=** the upper boundary for a short call.
Day shows intraday levels, expiry shows weekly or monthly carry levels, and
a merged expiry day has only the intraday row. No strike input is required.
These are trend-break levels on the named future, not predictions of option
premiums. Premiums can spike before the underlying breaks a level.

Use the first completed adverse futures close (5-minute intraday, 15-minute
carry) or the time exit 15 minutes before the applicable close, whichever
comes first. Manually close **both legs of that spread**. No automatic
orders, position sizing or monitoring. A new forecast is not a trailing stop.

- **Intraday:** before four complete consecutive bars, only provisional
  structure is available. Before the first bar use a verified previous
  closing bar if available. With 1-3 bars use opening extremes plus 0.25
  mean bar range. From four bars use nearest chart support/resistance on
  up to 12 preceding bars, buffered by 0.25 mean true range. Reserve the
  most recent completed close for breach checks where possible.
- **Carry:** independently require five complete prior sessions of the same
  covering future. Use daily extremes, within-session confirmed 15-minute
  swings and current completed structure. Reserve the latest check candle.
  Buffer by the greater of half the mean within-session 15-minute true
  range and 10% of mean daily range. Overnight gap risk is modeled separately.
  If a carry side is not wider than the corresponding confirmed intraday
  side, flag a conflict, never force a wider level. An unavailable intraday
  stop does not suppress carry.
- Cap levels to calculated travel limits translated using contemporaneous
  futures basis, rounded inward to listed ticks. Breaches, price through a
  level awaiting confirmation, missing bars and stale inputs have distinct
  states. With insufficient evidence, show the calculated travel boundary
  as **spot invalidation only**. Last-session data supports planning only.
  Snapshots age out after 60 seconds. History keeps the original dated
  output and older four-leg results are not re-screened.

PE and CE rows are **alternatives**, not a combined payoff. Each requires
a confirmed fresh stop, both forecasts for the same target and the selected
slot's actual listed expiry. Intraday uses both Day ranges; carry uses both
Expiry ranges. Convert the adverse stop to spot by subtracting futures minus
spot. The short put must be strictly below spot, both lows and the translated
level. The short call must be strictly above spot, both highs and its
translated level. Require absolute short delta <= 0.15 and a farther OTM
hedge of the same type, index, expiry and lot. Require synchronized liquid
quotes and opening credit (short bid minus long ask) strictly between zero
and wing width. The re-quoted shortlist is not exhaustive.

Reprice both legs at their own IV and remaining time. Reward is the lowest
modeled net gain at the planned exit across unchanged spot and both
forecast close midpoints. Stress an immediate and late breach, both at
the trigger and beyond. Overshoot uses the 90th percentile of adverse
candle moves (at least 15 adjacent pairs within sessions) plus five basis
points of spot for basis drift. Carry adds the 90th percentile absolute gap
(at least five verified gaps); use up to 21 sessions. Stress parallel IV
shifts of -1, 0 and +1 points and +2 short/+1 hedge. Allow half the spread
plus one tick per exit leg, doubled under stress, and round-trip charges.
Net credit is opening credit times lot less estimated costs; subtract the
closing debit for modeled reward. Require stressed loss of at least one
paise and **reward/loss >= 1 before rounding**. Rank by highest ratio, then
smaller intact loss, tighter spread, depth and deterministic strikes. Intact
expiry loss is `(width - credit) * lot` plus settlement costs at the hedge
strike; deeper exercise, legging, gaps and slippage may cost more. No new
entry inside the last 30 minutes. These are not guarantees or probabilities.

### Release prerequisites, inference and retention

1. Publish the additive `[options].[IndexPricingObservations]` table and
   existing `[options].[IndexAnalysisRuns]` objects from the SQL project
   before the API/UI and ingestion worker. Verify the
   exchange calendars cover the targets and the account has read access to
   quotes and historical data. No EF migrations or new scheduled job.
2. The existing public valuation refresh appends dated NSE/BSE `Div Yield`
   and verified RBI 91-day T-bill auction cut-off YTM revisions. Use
   latest observations known by cutoff: 7 IST calendar days maximum for
   dividend yield and 14 for the bill. For fractional yields `y`, continuous
   proxies are `ln(1+y)` and `ln(1+y*91/365)*365/91`. A complete
   `Options:PricingOverrideIndex`, `Options:PricingOverrideAsOf` (ISO date,
   age 0-7), `Options:RiskFreeRate` and `Options:DividendYield` (continuous
   fractions) takes precedence. Missing assumptions do not block ranges or SLs.
   [Standard Zerodha retail charges](https://zerodha.com/charges/) are
   estimated for one lot, two entry and two exit orders, reviewed 2026-12-15
   through expiry 2027-03-31. Include exchange fees, brokerage, STT, stamp
   duty, GST and regulatory fees. Alternatively configure a positive
   all-in `Options:CostPerLeg` per round trip per lot and `Options:CostOverrideAsOf`
   (age 0-30 days). An invalid fee override blocks pairs. The existing
   `MARKETEDGE_OPTIONS_RISK_FREE_RATE`, `MARKETEDGE_OPTIONS_DIVIDEND_YIELD`
   and `MARKETEDGE_OPTIONS_COST_PER_LEG` override numeric settings only.
   **`Options:EnableSpreadReferences` defaults to false.** Keep it disabled
   until pricing feeds, tariff, bid/ask stress parameters, liquidity and
   multi-session replay have been validated in the target environment.
   The switch only gates new pairs; reasons and SLs remain visible.
3. `Options:AiEnabled` gates the existing `AzureAiFoundry` Responses deployment.
   Verify Responses API strict structured outputs (`text.format.type=json_schema`),
   `store:false`, tokenizer compatibility and the deployment's
   own retention/monitoring policy before live use. Non-storage on the request
   is not a guarantee about provider-side abuse monitoring. Configure model
   token prices for cost estimates. No tools, web search or automated retry.
   Each eligible run makes one forecast request with compact derived context,
   including 1/5/20-session close returns, dated VIX/crude, chart and OI offsets,
   term IV and available Greeks.
   Count instructions, response schema and input with `o200k_base` plus 128 framing tokens
   within 2,500; output limit 800. The overall deadline is 165 seconds with
   up to 90 for capture and 50 for inference.

Foundry estimates four signed percentage offsets and a direction for each
verified target. The server translates offsets to points using the same
anchor, without blending or clipping to the baseline. It rejects wrong roles,
out-of-scale offsets (absolute value at least 100%), unordered or nonpositive
bands, travel missing the anchor or close band, and expiry travel not covering
Day travel. Bullish/Bearish require a close midpoint above/below the anchor;
Neutral requires a close band spanning it. Factors and risks are allowlisted.
Disabled, invalid, over-budget or failed
inference returns **Calculated - non-AI** when supported. Missing targets or
insufficient data can produce only explicitly partial calculations/errors.
These are not successful AI results. Provider HTTP errors show the status and
a short explanation, never the raw response. A network failure without HTTP
status is reported separately. No fallback initiates a second model request.

`GET /api/india/options/analysis/history?indexCode=NIFTY50&slot=W1` reads the
latest 20 successful outputs per signed-in user, index and slot, even without
Zerodha. For new AI results, `outlooks` contains the model's validated
forecasts and `calculatedOutlooks` the matching baseline, in one record.
Older AI-selected scenarios remain labelled as legacy, without backfilling
or reinterpreting them. Completion and retention are atomic, ordered by completion and ID.
Duplicate UUIDs cannot incur a second call. A running claim blocks a parallel
run in the same slot; abandoned claims expire on the next run after four
minutes. Minimal claim metadata survives pruning for idempotency. Only
validated predictions, derived risk/exit references, versions, usage, cost,
dates and limitations enter the output JSON. No broker account, quotes,
premiums, candle/chain data, leg analytics, prompt or raw response is stored
by this workflow. History is not a replayable market dataset.

## Technicals: P/E relative to index movement

Technicals compares the selected index's **published daily P/E and same-session
closing level** across all stored history. There are no chart-period buttons.
The graph has separate labelled P/E (x) and index-close (points) axes, a legend,
dated tooltips and an observations table including actual capture timestamps.
P/E is a valuation ratio, not a percentage. Different axis scales and visual
co-movement do not establish predictive power; no range-prediction model is built.

- NIFTY50 comes from NSE's public
  `content/indices/ind_close_all_DDMMYYYY.csv` daily report.
- SENSEX comes from BSE's public
  `Downloads/AllIndices/AllIndices_DDMMYYYY.csv` daily report.
- Each observation validates its index identity and report date. BSE's report
  dates are month/day/year; NSE's are day-month-year. The archive filename and
  report date must agree.
- Index close is parsed from the same official CSV row as P/E, with the same
  index and trading-date validation. It is not a last-traded intraday quote.
- This is not an average of constituent stock P/Es, a derived PAT multiple, or a
  proxy borrowed from the other index. Published historical methodology is kept
  as reported; prior periods are not recalculated using today's constituents.
- Only actual publisher observations are stored and plotted. Missing reports,
  holidays and unpublished P/E values are not filled with zeroes, carried forward,
  or estimated. An accessible observations table accompanies the chart.
- The latest card retains its actual as-of date, even after a failed refresh.
  Source warnings, last successful check and available-history start remain
  visible; a published unavailable latest P/E does not silently reuse an older
  ratio as current.

Publish the additive `[options].[IndexValuationObservations]` table before
deploying the updated worker. `[options].[IndexPeHistory]` and
`[options].[IndexPeSources]` remain compatible latest-value/status caches.
The existing weekday 20:00 IST
index-data run captures the initial year and subsequently rechecks a recent
overlap for corrections. Explicit stock/sample/sector/limit scopes and US jobs
do not make P/E provider calls. No additional scheduler or broker login is needed.
Provider errors retain prior history, record source failure and fail the run
rather than claiming successful fresh data. Initial backfill uses actual archive
reports and the verified calendar where available, including special sessions;
it does not assume every weekday traded or every weekend was closed.

`GET /api/india/options/technicals?indexCode=SENSEX` returns all history using normal
application authentication and stored data only. The optional API `range` defaults
to `all`; `1m`, `3m`, `6m`, `1y` remain compatible for existing clients but are not
UI controls. Neither endpoint reads nor index changes trigger collection.

### Point-in-time availability

The observation key is `(IndexCode, TradeDate, CapturedAt)`. A material change to
P/E, its unavailable reason, index close or source URL appends a revision; unchanged
recaptures do not rewrite history. A value reverting to an earlier value is still a
new revision. The legacy latest-value cache and revisions are updated atomically.

`knownAt=2026-12-14T14:00:00Z` selects the latest revision of each trading date that
MarketEdge had actually captured by that instant. The response exposes the cutoff,
per-point capture time and provenance. Future corrections, later backfills and
current provider-health information are not leaked into historical reads.

Trade date is not data-availability time. Publication timestamps are not supplied
by these files, so the app does not invent them. During upgrade, existing P/E rows
retain their original capture timestamps with a null closing level; downloaded
closing levels are captured at the actual new fetch time, never backdated. Revisions
overwritten before this change cannot be recovered. Backfilled history is useful
for exploratory comparisons, but was not known to MarketEdge on those trade dates.
Future forecasting must use the capture cutoff and freeze its exact input evidence;
this feature does not yet version all other Fundamentals or market inputs.

## Fundamentals

Choose NIFTY50 or SENSEX and a financial quarter. The default is the latest
completed calendar quarter in IST, even if results are not yet available. The
summary row expands into all verified constituents, including companies that
have not reported and identities that could not be mapped to the stock catalogue.
Stored fundamentals remain readable without a current Zerodha session.

- **Reported** counts sourced selected-quarter results, not the number of stocks
  with complete year-ago comparisons. `% reported` divides by all constituents.
- **Sales / Operating Profit / PAT** summary YoY changes compare summed amounts
  for matched current/year-ago company pairs separately for each metric. They are
  not averages of individual growth rates.
- PAT also exposes the actual current/year-ago totals in INR crore at index and
  company level. It is reported PAT, including losses and exceptional items,
  not adjusted earnings.
- **Median EPS** is median company EPS YoY change, not official index EPS or a sum
  of per-share amounts. It uses reported EPS tied to the financial quarter, never
  analyst estimates or announcement-date EPS slots.
- A percentage is `(current - prior) / abs(prior) * 100`. Zero or missing bases
  are unavailable; loss bases are labelled. Aggregate totals can have a zero base
  even when individual company amounts are known.
- **% growing** is companies with positive PAT greater than year-ago PAT, divided
  by every constituent. Missing comparisons remain explicitly unknown rather
  than being described as declining companies.
- Every summary growth metric shows comparable-company coverage. Comparisons
  require the same reporting basis and provider. Consolidated results are
  preferred; standalone fallback remains labelled.
- **Reported on** is only a verified date associated with that financial quarter,
  otherwise unavailable. A capture date is not a filing date.
- Market cap is the dated latest stored snapshot, displayed in INR crore; it is
  not historical quarter-end market cap.

All quarters use the **latest captured verified membership**, with its observation
date visible, rather than claiming historical quarter-end composition. Membership
is independent of index weights and includes unmapped identities. Missing sources,
refresh failures and membership older than seven days are explicit. An unavailable
source never becomes an empty successful index or fabricated member list.

`GET /api/india/options/fundamentals?indexCode=NIFTY50&quarterEnd=2026-09-30`
is read-only and uses normal application authentication. Omit `quarterEnd` for
the default. It returns quarter choices, all company rows, summary/coverage,
membership provenance and warnings; it does not call a broker or data provider.

### Data prerequisites

Publish the additive dacpac tables `[options].[IndexMembershipSources]`,
`[options].[IndexMembershipHistory]` and `[options].[StockQuarterlyFundamentals]`
before running the updated India fundamentals ingestion. No EF migrations or
data deletion are required. Existing latest-snapshot tables remain compatible.
Quarter history starts from financial periods actually supplied by the existing
reported-results provider; absent periods are never reconstructed from today's
snapshot.

Use the existing ingestion environment and CLI for a scoped initial backfill:

```powershell
Set-Location src\MarketEdge.Ingestion
python cli.py ingest fundamentals --market india --symbols RELIANCE,TCS --backfill-history
```

Omit `--symbols` to backfill the selected whole-catalogue universe. Normal India
stage-2 fundamentals jobs also refresh the index-member union through the existing
worker/CLI flow, including when there are no stage-2 stocks. Explicit single-stock,
sample, sector and limit scopes are not silently expanded. No schedule is enabled
by deployment. Source access failures are reported and may require a later retry;
fixture tests do not establish that a live provider is currently reachable.

The existing India fundamentals schedule runs on **weekdays at 20:00 IST** when
enabled. Its verified index-member union bypasses the reported-data cache every
run, refreshes quarterly records and market caps, and fails explicitly if required
history or market-cap capture fails. Unrelated Stage 2 stocks keep their existing
cache behavior. The page consumes the nightly-updated technical market-cap snapshot
(or a newer dated catalogue observation), rather than a separate stale cache.

The page shows the latest fresh-index run status and last successful check.
Failed or incomplete refreshes retain earlier captures and do not become successful
jobs. Missing provider fields, non-comparable operating-profit definitions, and
unverified filing dates remain unavailable; the job does not invent them. In
particular, reported aggregate PAT can be affected by exceptional items and
corporate actions. External comparisons must use the same quarter and basis.

The sections below document shared broker setup and **retained legacy forecast
backend** behavior. Forecast generation and the old analysis/strategy panels are
not features of the rebuilt page.

## Database deployment

All new feature tables live in `[options]`. Existing stocks, financials and jobs
stay in `[dbo]`. Schema ownership remains the SQL project; do not use EF migrations.

```powershell
dotnet build src\MarketEdge.Database\MarketEdge.Database.sqlproj
sqlpackage /Action:Publish /SourceFile:src\MarketEdge.Database\bin\Debug\MarketEdge.Database.dacpac /TargetServerName:localhost /TargetDatabaseName:MarketEdge /p:TrustServerCertificate=True
```

Publishing seeds the two index definitions, not constituent weights or exchange
calendars. Existing stock seed data is still managed separately.

For hosted releases, use the existing `deploy\deploy-database.ps1` and
`deploy\deploy-apps.ps1` scripts without `-SeedData` or `-Configure` when the
production connections are already configured. With frontend dependencies
already installed for the current lockfile, set `$env:SkipNpmInstall = 'true'`
before the application deployment to rebuild the SPA without reinstalling its
packages. Database deployment retains its data-loss protection.

The worker automatically refreshes public reference data before forecasts and in
its supervised collector. Users do not need to enter routine trading dates,
closing times, rates, dividend yield or a fixed cost allowance.

- NSE cash-market holidays and normal hours come from the public NSE endpoints.
- BSE holidays come from its separate equity calendar; cash hours use BSE notice
  20260801-1. Known exceptional sessions have their own dated exchange notices.
- Only published calendar years are populated. Unverified special-session hours
  remain explicit gaps, not invented closures or ordinary weekdays.
- NIFTY50 membership comes from Nifty Indices. The approved weight source is the
  issuer-published Nippon NiftyBeES monthly portfolio, joined to members by ISIN
  and equity-normalized to 100%. This is prominently labelled a **dated ETF
  holdings proxy, not official or live index weights**. Raw equity NAV coverage,
  source date, source URL and method are retained. Snapshots older than 62 days
  are rejected; constituents must map to existing stock catalogue records.
- No complete public SENSEX weight source is currently integrated; its weighted
  fundamentals remain unavailable rather than borrowing NIFTY weights.

The worker `/status` exposes the active rules under `optionsCollector.configVersion`
and reference refresh outcomes under
`optionsCollector.referenceData`. Failed sources retain explicit warnings and
retry with bounded backoff. Successful sources refresh daily. Existing manual
overrides and historical snapshots are preserved. Administrator metadata overrides
remain available through the protected API, not an import/editor section in the
forecast workspace.

Zerodha's daily instrument master is the only source of listed option expiry
dates, strikes and lot sizes. Weekly selects the nearest listed expiry strictly
after today; same-day expiry belongs to Expiry Intraday. Monthly selects a listed
monthly-style contract by its existing three-letter month symbol, validated
against its actual expiry, exchange, strike and option type. It never assumes the
last listed date in a month is the monthly expiry, constructs a trading symbol or
uses imported expiry flags to select a contract. Unknown monthly naming fails
explicitly rather than guessing. The master is not a holiday/session-hours
calendar. The workspace never hardcodes Tuesday or invents missing trading dates.
When application authentication is enabled, metadata writes require the separate
`Options.MetadataAdmin` role (configurable via `Options__MetadataAdminRole`);
ordinary API read access is insufficient.

## Zerodha configuration and login

Configure these on the API using environment variables or secret storage, never
by committing credentials:

| API setting | Purpose |
|---|---|
| `Options__KiteApiKey` | Paid Kite app API key |
| `Options__KiteApiSecret` | Kite app secret; server only |
| `Options__KiteRedirectUrl` | Exact callback URL registered with Kite, ending `/api/india/options/connection/callback` |
| `Options__TokenEncryptionKey` | Base64 random 32-byte AES key shared securely with the worker |
| `Options__AiEnabled` | Enable final AI selection using the existing Foundry configuration; disabled selection is recorded as terminal `skipped`, without a provider call |

Use the official **Connect to Zerodha / Re-login** button. Broker login is
separate from MarketEdge application sign-in. Do not enter broker passwords,
two-factor codes or access tokens into MarketEdge forms.

Kite documents access-token expiry at **06:00 IST the next day**, not 24 hours
after login. Revocation/master logout can expire a session earlier. Re-login
requires the user; ordinary retail access does not imply a usable refresh token.
Saved forecasts remain readable without a current broker session.
The generic job list, detail and cancellation endpoints also enforce forecast
ownership for options jobs; other accounts cannot inspect or cancel them.

Daily technicals use the same verified completed-session cutoff as broker history
capture. Today's candle is included only after the published session close plus
the fifteen-minute publication grace; unfinished candles remain excluded.

API and worker must share the same encryption key. The stored credential is
AES-GCM authenticated with the account scope as additional data; plaintext tokens
must never be logged, sent to AI or stored in browser storage.

## Worker configuration

See [the worker environment example](../src/MarketEdge.Worker/.env.example).

| Environment variable | Purpose |
|---|---|
| `MARKETEDGE_KITE_API_KEY` | Same app key as the API |
| `MARKETEDGE_OPTIONS_TOKEN_KEY` | Same base64 AES key as the API |
| `MARKETEDGE_OPTIONS_ENABLED=true` | Enable prospective quote capture/reconciliation after deploying the schema |
| `MARKETEDGE_OPTIONS_RISK_FREE_RATE` | Optional annual continuously compounded rate for model-dependent metrics |
| `MARKETEDGE_OPTIONS_DIVIDEND_YIELD` | Optional annual index dividend yield for model-dependent metrics |
| `MARKETEDGE_OPTIONS_COST_PER_LEG` | Optional round-trip rupee cost estimate per option leg per lot |
| `MARKETEDGE_OPTIONS_RETENTION_DAYS` | Unlinked capture retention, default 30 and minimum 7 days |
| `MARKETEDGE_OPTIONS_ENTRY_MINUTES_BEFORE_CLOSE` | Expiry intraday fresh-entry cutoff, default 30 minutes before session close |
| `MARKETEDGE_OPTIONS_EXIT_MINUTES_BEFORE_CLOSE` | Expiry intraday planned exit, default 15 minutes before session close |

Zero dividend yield is an explicit assumption, not a missing value. A rate of
`0.06` means 6%, not `6`. Review rates/yield and trading-cost assumptions before
use. All-in costs must cover expected brokerage, exchange/regulatory charges,
applicable transaction taxes and slippage for the selected size. This initial
allowance is not a broker fee quotation or a guarantee of actual charges.
These inputs do not replace quoted option premiums: the rate and dividend yield
are used for IV/Greeks and hypothetical future repricing. Trading costs are
deducted from strategy payoffs; the Kite API subscription is not a per-trade cost.
Zerodha's hypothetical-order charges API is not yet integrated, and actual future
fill prices/slippage cannot be known in advance.

Missing model inputs do not block forecasts or valid quote-based expiry-payoff
alternatives. IV, Greeks, model-implied probabilities, future repricing and
estimated stop losses remain unavailable when unsupported. Missing charges mean
gross-before-charges payoff values are shown separately; net profit, net maximum
loss and net hypothetical reconciliation remain unavailable, never zero-cost
successes. Explicitly configured model behavior remains available.

The worker's supervised collector samples REST quotes approximately every 20
seconds for relevant active forecasts, separately from queue analysis. Requests
are rate-limited and instruments are cached daily. This is **sampled data**, not
a continuous exchange tick archive. The worker `/status` exposes collector health.
Nightly forecasts include today's daily candle only after the actual published
spot-session close plus a 15-minute publication grace; live unfinished candles
remain excluded. After-hours Daily/Weekly/Monthly forecasts can include
**planning-only** alternatives, never fresh entry instructions. References must
belong to the verified last completed session, with contiguous calendar coverage
through today. The quote window starts fifteen minutes before spot close and
includes dated post-close updates on that same session date; these are not
asserted to be official closing prints. Last-traded premium fallbacks additionally
require an actual trade no later than fifteen minutes after spot close.
The calendar lookback is fourteen days; missing coverage does not become an
assumed weekday. Live underlying/option freshness and cross-leg skew checks remain
unchanged. Expiry Intraday never receives this after-hours relaxation.

Broker epoch placeholders such as `1970-01-01` are missing timestamps, never valid
observations. Outside the live session, the worker may restore one actual persisted
broker batch for the **same account and index**, validated against the last
completed session window. Original observation/capture times and the source batch
remain explicit; data from different batches are not mixed. Restoration is
for planning only, never for a live entry or Expiry Intraday. If neither a usable
broker observation nor a verified snapshot exists, the missing source is reported
explicitly rather than producing an invented price or stop.

Planning premiums use retained bid/ask references when valid. If the closed
market has no usable book, an explicitly labelled last-traded reference requires
a broker trade timestamp in the closing trade window. Such references do not count
as executable book liquidity. Every plan requires live revalidation, has no live
IV/Greek/repricing claims, and is excluded from hypothetical entry P&L: capturing
a closing reference is not observing an entry. Irrelevant uncovered far expiries
are excluded without creating a warning for each future year.
Retain forecast-linked input/path evidence; only unlinked captures expire
automatically. Monitor storage growth and configure an archival policy before
large-scale use.

Forecast creation permits only one queued/running forecast per account, index
and mode. Reusing the same request ID returns the original run; duplicate queue
deliveries cannot restart an already claimed forecast. If a worker terminates
after claiming a run, it deliberately does not regenerate trades retrospectively.
After confirming no worker is still processing that run, an administrator must
mark that specific `[options].[ForecastRuns]` row and its linked `[dbo].[JobRuns]`
row failed in one transaction, record the interruption in both error messages,
and set the job completion timestamp. Preserve existing evidence and request a
new forecast with current inputs rather than resetting the old run to queued.

## Forecast modes

- **Daily:** before 14:00 IST on a trading day, target today's close; at/after
  14:00, target the next trading session. Non-trading days roll forward.
- **Weekly / Monthly:** actual eligible broker-listed expiries strictly after
  today, not fixed day counts or manually supplied expiry classifications.
- **Expiry Intraday:** selling-oriented mode for today's actual expiry session.
  Initial fresh-entry cutoff is 30 minutes before close and planned exit is
  15 minutes before close (15:00/15:15 in a normal session). It is independent of
  the daily 14:00 rollover. These are analytical instructions, not executed exits.

Normal selling uses an eligible expiry covering the target. Buying compares
eligible later expiries and excludes same-day expiry. The UI shows the exact
target, contract expiry and time remaining.

## Analysis, valuation and strategies

Only dimensions receive 0-100 scores. A high technical/fundamental score means
more bullish evidence; a high volatility score means greater volatility, not
bullishness. Scores are not winning probabilities.

Individual indicators are shown separately rather than hidden behind category
scores. Bullish/bearish directional signals use signed fills; VIX, OI, volatility,
liquidity and other non-directional evidence stay contextual. Per-indicator
`signalContribution` reconciles to the coverage-adjusted directional aggregate:
the three correlated SMAs share one trend vote, while RSI/MACD have their own
votes. These contributions are not index-price points or probabilities. Context
indicators have no fabricated numeric direction weight. Methodology and detailed
explanations are behind keyboard/touch-accessible info controls.

Fair-value ranges use available trailing reported EPS and sector peer multiples.
They are model estimates, not analyst targets. Four distinct valid quarters are
required; exceptional-item adjustments are unavailable unless the stored data
supports them. Banks/financials without book-value/ROE inputs show unavailable.
Missing or stale inputs are disclosed, not filled by AI.

The second input group reuses existing MarketEdge data rather than launching new
stock-by-stock inference. Current-quarter stored stock AI intrinsic-value bounds
take precedence; their base is the deterministic midpoint. AI results for an older
reporting quarter are not reused. Next are existing analyst twelve-month targets
captured after the stored results announcement, then the reported trailing-EPS /
same-sector peer-P/E calculation where appropriate. Source, age, original forecast
horizon and unavailable inputs remain visible per stock.

The covered-weight structural index sensitivity is
`spot * (1 + sum(weight * (stock value / captured stock price - 1)))`.
It shows each stock's index-point contribution and separate AI/analyst/mathematical
coverage. Uncovered stocks stay at captured prices; their missing valuations are
not extrapolated from covered stocks. This is explicitly **structural context**,
not a claim that twelve-month targets will be reached by tomorrow or next expiry.
Both this second input group and refreshed market evidence reach the one final
selector; only the selected run's deterministic horizon bands can be returned.

Selling always has protective option legs. Buying includes outright long
calls/puts and debit spreads. ITM-to-OTM comparisons show the premium/probability
trade-off; cheaper OTM options are not inherently safer.

Each suggestion discloses per-lot payoff, estimated costs, contractual maximum
loss, technical index stop, estimated stop loss, premium target and time exit.
Technical stops are not guaranteed fills or loss caps. Broker margin is not
equivalent to contractual maximum loss.
Selected Selling plans prominently expose their actual index-level breach
condition (exit at/below support, at/above resistance, or either boundary for
two-sided hedges). Missing fees or IV models do not prevent ranking a valid
gross-payoff planning watchlist, but the AI cannot invent absent contracts or SLs.

The former Analysis, Constituents, Selling and Buying panels are no longer
rendered by the single-page Fundamentals interface. Persisted forecast payloads
and their numerical bands remain available through the retained backend APIs.

## Crude and dated news context

Crude uses the nearest eligible broker-listed MCX CRUDEOIL future (INR/barrel).
If unavailable, completed Brent futures daily closes from Yahoo Finance are an
explicitly named **USD alternative**, not an equivalent MCX quote. Source,
currency, previous close, change, capture time and observation/session-date
precision remain visible. Crude is cached for five minutes.
Deliberate forecasts bypass the crude/news/flow caches and attempt a new capture;
the broker master and effective-dated financial records retain their own lifecycle.

FII/FPI and DII cash activity comes from the official NSE dated CSV, in INR crore.
The source date and gross buys/sells/net values are preserved. This is the latest
reported end-of-day cash activity, not live intraday flows or F&O positioning.

Public RBI press-release RSS, or a dated market-news RSS fallback, supplies at
most five short linked headlines, cached for one hour and bounded to seven days.
These are untrusted news context, **not a scheduled economic-events calendar**.
No articles or external instructions are sent to the model. The macro score is
only a transparent oil-importer heuristic, `50 + clamp(-crude change %, -50, 50)`;
coverage is partial because rates and FX are not captured. Raw FII/DII activity
adds evidence coverage, not an invented calibrated index-return coefficient. It is not a
calibrated index-return effect and is not an extra directional-weight vote.

## One final AI call

Get Forecast first calculates and persists deterministic results. One final
compact call through MarketEdge's existing AI integration selects a supplied
range scenario and eligible low/medium/high-risk candidate IDs for buying and
selling. It cannot invent strikes, probabilities, targets or risk values.
Range selection is independent of trade eligibility: no defensible entry does
not erase an available numerical range. The compact input can include crude and
up to three dated headlines, reducing to one headline before exceeding the
existing budget. AI-input numerical values are rounded deterministically to four
decimal places; persisted/displayed engine values retain their original precision.

No company-by-company calls, live-tick calls, web research or tool calls are used.
The response is validated; cache reuse avoids an additional call. Inference
failure leaves deterministic results accessible and explicitly marks AI selection
unavailable. Relative risk tiers do not mean any options trade is safe.

## History and reconciliation

Every deliberate generation creates an immutable timestamped version. History
compares original ranges/direction with observations and independently evaluates
each generated strategy as a **hypothetical** alternative, never an actual trade.
Alternative profits must not be added into a claimed portfolio return.
One forecast may be active per account/index/mode. Duplicate queue delivery cannot
run the same forecast twice. Other indices, modes and accounts can queue independently;
existing weekly analysis-job uniqueness rules continue to apply to their own jobs.

Because capture is sampled, an observed first stop/target cannot exclude an
earlier event between samples. These strategy outcomes are labelled partial,
not certain fills. Missing legs, stale exit quotes and incomplete paths produce
explicit pending/unavailable results. No expired option premium is reconstructed
from an index candle. Capture must be running prospectively; old price history is
not a history of forecasts the system actually issued.

Official closing values and continuous tick-path verification are not implied by
a sampled near-close observation. After session close, an authenticated broker
daily-candle backfill can complete the terminal-close comparison; path coverage
remains partial. Probability estimates are labelled by their
model and event definition, not presented as calibrated historical success rates.

## Validation

```powershell
Set-Location src\MarketEdge.Worker
python -m unittest test_options_engine test_options_pipeline -v
```

Also build the SQL/API projects and client application, and run the focused API
options tests. Live broker integration requires configured credentials, published
tables, imported official metadata and an authenticated session.
