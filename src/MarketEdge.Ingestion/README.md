# MarketEdge.Ingestion

The data-ingestion pipeline for MarketEdge. This is the **only** component that performs
live yfinance calls. It fetches daily bars, technical snapshots, and (best-effort) analyst
/ EPS fundamentals into SQL Server, where the Stage 2 sector-rotation worker reads them as
base data instead of fetching from yfinance itself.

See `specs/005-data-ingestion/` for the full specification and `specs/002-stage2-analysis-worker/`
for how the worker consumes the ingested tables.

## Tables (dacpac)

Defined in `src/MarketEdge.Database/Tables/` (built/published via the SQL project):

| Concern            | India table             | US table            |
| ------------------ | ----------------------- | ------------------- |
| Ticker master      | `IndianTickers`         | `USTickers`         |
| Daily technicals   | `IndianTickerTechnical` | `USTickerTechnical` |
| Analyst snapshot   | `IndianAnalystSnapshot` | `USAnalystSnapshot` |
| EPS forecasts      | `IndianEpsForecasts`    | `USEpsForecasts`    |
| Daily OHLCV bars   | `IndianBars1D`          | `USBars1D`          |
| Index membership/status | `options.IndexMembershipHistory`, `options.IndexMembershipSources` | — |
| Dated reported quarters | `options.StockQuarterlyFundamentals` | — |
| Point-in-time index P/E + close / latest cache / status | `options.IndexValuationObservations`, `options.IndexPeHistory`, `options.IndexPeSources` | — |

## Setup

```powershell
cd src/MarketEdge.Ingestion
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
copy .env.example .env   # then edit SQL_CONNECTION_STRING if needed
```

Requires the Microsoft ODBC Driver for SQL Server and the MarketEdge database published
from `src/MarketEdge.Database/` (with the catalog tables `IndianStocks` / `USStocks`
already seeded).

## Usage

```powershell
# Seed the ticker master (plus the market benchmark) from the catalog.
python cli.py seed tickers --market india --limit 200

# Ingest daily bars — the Stage 2 base data (critical path).
python cli.py ingest bars --market india --limit 200

# Compute & store the latest daily technical snapshot + market caps.
python cli.py ingest technical --market india --limit 200

# Best-effort analyst / EPS forecast ingestion.
python cli.py ingest fundamentals --market india --limit 200
```

### Universe selectors (all subcommands)

| Flag            | Meaning                                            |
| --------------- | -------------------------------------------------- |
| `--market`      | `india` or `us` (required).                        |
| `--limit N`     | Cap the number of tickers (ordered by symbol).     |
| `--test-sample` | Restrict to catalog rows flagged `IsTestSample=1`. |
| `--sectors a,b` | Restrict to the given `SectorId` values.           |
| `--symbols a,b` | Restrict to these exact catalogue symbols.        |

## India index fundamentals and quarterly history

The existing India `ingest fundamentals` command also refreshes **observed** NIFTY50
(50 companies) and SENSEX (30 companies) membership. This is independent of index
weights and does not create a scheduler, enable a schedule, or trigger ingestion from
a page load. The additive `options` tables above must exist; a missing table/column
is logged and the command exits nonzero rather than claiming success.
Exchange membership refresh runs only for unrestricted India jobs or intentional
`--include-index-members` jobs without limit/sector/sample scopes. Ordinary explicit
symbol, limit, sector and sample commands do not call either exchange membership
source or fail because of an unrelated exchange outage; schema validation and
selected-universe ticker seeding still apply.

Membership uses the official Nifty constituent CSV, with the NSE archive as fallback,
and the official BSE SENSEX endpoint, falling back to the official beta BSE `.aspx`
constituent grid (including its ordinary public Web Forms pagination) and the legacy
JSON representation.
An HTTP 200 response is insufficient: only complete, unique 50/30-member lists with
valid ISIN-shaped identities and company names are accepted. An empty HTML/Angular
shell, an error page, duplicate identities or a partial list is a **source failure**,
not an empty index. No members or weights are hardcoded. In particular, BSE may
serve a shell/block page instead of constituent data; until it supplies a valid
identified table, SENSEX remains explicitly unavailable/stale. The beta endpoint has
been verified to return 25 identities on page 1 and five on page 2; only the combined,
unique full 30-member list is accepted. A failed/repeated/partial pager never persists
a truncated snapshot. Duplicate non-null mapped `StockId` values are rejected too.

Mapping is official ISIN → NSE equity symbol → exact `IndianStocks.Symbol`; the
Nifty CSV itself is also an official ISIN/symbol crosswalk. Company names are never
fuzzy-matched. Unmapped companies are still persisted with their ISIN/name and
`StockId = NULL`, and each mapping gap is logged. A snapshot is replaced atomically;
source errors retain the last successful snapshot and update `LastAttemptAt` /
`LastError` without changing `LastSuccessAt`. `SnapshotDate` is the UTC capture date,
**not** an asserted index-effective date. A validated same-day snapshot is reused
without changing its original capture times. `--force` bypasses this membership cache.
Same-day rewrites preserve capture times only when the identity, mapping **and source
URL** are unchanged. Cache reuse retains and reports any recorded source failure
(including a nonzero result), and still logs every unmapped company; it never clears
source status merely because a complete cached list exists.
Membership-source failure produces a nonzero exit after best-effort fundamentals
processing; per-symbol failures remain best-effort and are logged.

On unrestricted India runs, mapped members of both last successful indexes remain
in the fundamentals universe even when `--missing` or `--earnings-window-days` would
otherwise exclude them. `--symbols`, `--limit`, `--sectors`, and `--test-sample` remain
hard boundaries on ordinary/manual commands: they never expand to unrelated index stocks.
The CLI starts from the catalogue, not Stage 2 selections. US ingestion is unchanged.

The worker's normal India fundamentals job opts into `--include-index-members` because
its existing Stage 2 selection is passed as `--symbols`. This fundamentals-only flag
unions freshly verified mapped index symbols through an exact catalogue lookup, including
when the worker has no Stage 2 symbols, and deduplicates overlaps. With the flag and no
`--symbols` (and without limit/sector/sample scopes), the initial universe is **empty**,
so this becomes index-only rather than an
accidental whole-catalogue refresh. The worker supplies the flag only for its normal India
Stage 2 job, never universe-all or user-explicit symbol refreshes. It deliberately overrides
that worker-supplied symbol boundary, but **never** widens `--limit`, `--sectors`, or
`--test-sample`. User-explicit symbol refreshes do not receive the flag and remain scoped.
Explicit limit/sector/sample selectors still resolve their normal scoped catalogue
universe even with the worker flag and no symbols. `--backfill-history` bypasses cache
filters but still performs an intentionally requested index-member union; ordinary
backfills without the worker flag retain their explicitly selected universe.
Before any per-symbol requests, India fundamentals seeds exactly the selected universe
into `IndianTickers`, allowing newly included catalogue/index stocks to satisfy existing
snapshot foreign keys without waiting for bars or Stage 2 ingestion. No benchmark or
out-of-scope stocks are added; US behavior is unchanged.

The existing throttled Screener company-page fetch now retains **all** actual dated
rows from its quarterly-results table, not just the latest comparison slots. Revenue,
operating profit and net profit are normalized from INR crore to absolute INR; EPS
is rupees/share. Consolidated/standalone basis and provider URL are kept on each row.
TTM, annual/half-year headings, unsupported date labels, future columns and rows
without an actual financial amount are excluded. `ReportedAt` stays null unless a
source provides an actual reporting date; earnings-event dates and estimates never
become financial quarter ends or reported EPS history. Missing year-ago quarters
remain missing; the API performs complete-year-ago pairing.

The existing latest earnings, analyst and forecast snapshots keep their behavior.
History writes coalesce nulls only for the **same date, reporting basis, provider and
URL**. Screener can replace Yahoo history atomically; Yahoo cannot overwrite or fill
holes in an existing Screener row. Different bases never merge. Unchanged rows retain
their capture/update timestamps. A Yahoo income-statement fallback is accepted for
history only with explicit DataFrame metadata `reporting_basis` (`consolidated` or
`standalone`), `currency = INR`, and `period_type = quarterly`. Ordinary yfinance
statements do not establish this metadata, so those statements still serve the legacy
snapshot but are explicitly skipped/logged for new history rather than guessing basis.

### Explicit backfill

An old latest-snapshot cache cannot prevent initial history bootstrap: India
`--missing`, earnings-window and Screener cache checks consider dated reported-EPS
history too. To deliberately refetch all available quarters even when history/cache
already exists, use:

```powershell
python cli.py ingest fundamentals --market india --symbols RELIANCE,TCS --backfill-history
```

`--backfill-history` bypasses reported-data cache, `--missing`, and earnings-window
filters **inside the explicitly selected universe**, and does not widen selectors.
Existing process-wide Screener throttling, call budgets and circuit breakers still
apply. `--force` also bypasses the reported-data cache. Neither flag manufactures
unavailable history or changes schedule enablement.

### Nightly index verification

The existing India weekday fundamentals schedule defaults to 20:00 IST. Normal
Stage 2 jobs use `--include-index-members`, which now always fetches fresh reported
quarterly history and membership for verified index members, bypassing their
reported-data cache. Other Stage 2 stocks retain their previous cache behavior;
explicit stock/sample/sector/limit scopes and US jobs are unchanged.

Required index members must have verified mapped identities. Missing market caps,
failed history writes and unavailable quarterly captures produce a nonzero exit,
not a completed nightly job with old data. Earlier captures are retained. The API
reads the `IndianTickerTechnical` market-cap snapshots this job updates and exposes
PAT current/prior raw totals, plus fresh-index job status. Raw source fields that
are genuinely unavailable remain unavailable rather than being estimated.

### Official daily index P/E and closing-level history

The same normal India `--include-index-members` fundamentals job also refreshes
daily **reported** P/E paired with the **same row's official closing index level**
for NIFTY50 and SENSEX, including when there are no Stage 2 stocks. It uses only
these published official daily CSV archives:

- NSE: `https://nsearchives.nseindia.com/content/indices/ind_close_all_DDMMYYYY.csv`
  (`Index Name = Nifty 50`; `Index Date` is **DD-MM-YYYY**;
  `P/E` and `Closing Index Value`).
- BSE: `https://www.bseindia.com/Downloads/AllIndices/AllIndices_DDMMYYYY.csv`
  (`Index Code = SENSEX`, `Index ID = 1`, `Index Name = BSE SENSEX` or historical
  `S&P BSE SENSEX`; the CSV's `Date` is **MM/DD/YYYY**, unlike its filename;
  `P/E` and `Close`).

The first empty-history run requests the preceding calendar year independently
for each index. Later runs request from its latest stored date minus seven days,
bounded to that year; `--backfill-history` on an eligible worker/index job explicitly
rechecks the year. `index_pe.refresh(conn, backfill=True)` is also callable by a
controlled ingestion invocation. History is not pruned. Gaps remain gaps: an HTTP
404 never creates a row, and an unknown calendar date is not presumed closed.
Only explicitly non-trading or not-yet-completed verified
`options.ExchangeSessions` dates are skipped; unknown weekends are still probed
so special-session observations are retained. Completed verified trading sessions
with missing archives, and refreshes returning no valid observations, fail explicitly.
Coverage logs distinguish requested, observed, missing-404 and calendar-skipped dates.

All three valuation/cache/status tables must be published through the dacpac
before this path runs. Exact trade dates, positive finite `DECIMAL(18,6)` P/E and
`DECIMAL(20,6)` closes, original CSV URLs and actual UTC capture times are stored.
Explicit provider NA markers produce null P/E with an unavailable reason **and a
valid close**. Missing/NA/malformed/nonpositive closes reject the observation,
including when P/E is unavailable. Omitted columns, HTML, duplicate/wrong identities,
date mismatches, future dates and invalid amounts are failures too.
Neither constituent averages, constructed prices, proxy tickers nor one index's
values substitute for the other. `index_pe.parse_report` returns
`(pe, unavailable_reason, close)` from the same identified/date-verified row.

`options.IndexValuationObservations` is append-only, keyed by
`(IndexCode, TradeDate, CapturedAt)`. A material P/E, reason, close or source URL
revision appends a new actual UTC capture; corrections and A→B→A reversions do
not overwrite earlier knowledge. A repeat matching the latest paired observation
adds no version and keeps the original timestamp. Conflicting same-timestamp
captures or changed values with stale capture times are rejected. Transaction-held
update/range locks serialize overlapping jobs. `options.IndexPeHistory` remains the
backward-compatible latest P/E cache, and `options.IndexPeSources` remains source
status; neither cache replaces the revision history.

Before touching a legacy cache row, ingestion copies its exact original capture,
P/E, reason and source to observations if that key is absent, with **null close**.
An already preserved key is never rewritten or duplicated. Null close represents
only pre-paired-capture knowledge: an initial seed or lazy preservation never
attaches a newly fetched price to an old capture timestamp. A controlled one-year
backfill can capture historical trade-date closes **as known now**, not pretend
they were captured then. History older than the fetch window remains stored.
Source attempt/success times are also actual UTC, not trade dates.

Observations, the latest cache and per-index source status are committed atomically,
including valid dates from a partially failed refresh. A failed append or cache/status
write rolls back all three; failure status is then attempted separately. Failure
retains prior history and the last full-success time, sets `LastError`, and makes
the CLI/job exit nonzero without blocking the other provider or the existing
per-stock work. Requests use bounded
timeouts/two-attempt transient retries and pacing; HTTP 401/403/429 stops that
provider immediately, and three consecutive other source/parse failures stop the
remaining archive requests. There is no login/JSON-API fallback or access-control
workaround. An all-404 backfill is not a successful empty history.

The existing weekday 20:00 IST schedule is reused without enabling or adding a
schedule. This P/E path runs **only** when the existing `refresh_indices` worker
opt-in applies: India plus `--include-index-members`, without limit/sector/sample
boundaries. Explicit stock commands without that flag, legacy unrestricted commands
without that flag, and US jobs do not require the P/E schema or contact these sources.

### Focused tests

```powershell
cd src\MarketEdge.Ingestion
python -m unittest -q test_index_pe test_index_fundamentals test_stage4_history
```

These are offline tests using provider fixtures and mocked SQL connections; they do
not publish schema, alter a live database, or require live provider availability.

## 200-sample test

```powershell
python cli.py ingest bars --market india --limit 200
```

This resolves 200 catalog symbols, seeds them (plus `^NSEI`) into `IndianTickers`,
fetches the last 1 year of daily bars in throttled batches, bulk-upserts into
`IndianBars1D`, prunes anything older than the rolling 1-year window
(`DAILY_LOOKBACK_DAYS`, default 365), and refreshes each ticker's `BarsAvailable` count.
Swap `--market us` (benchmark `^GSPC`) for the US universe.

## Throttling

The throttle settings carry over from the worker (`YFINANCE_BATCH_SIZE`,
`YFINANCE_BATCH_DELAY`, `YFINANCE_MAX_RETRIES`) plus `YFINANCE_THREADS` for in-batch
parallelism. Fetching is **batched** (one HTTP request per batch of tickers, threaded by
yfinance) rather than per-stock, which is what makes a full run finish in minutes.
