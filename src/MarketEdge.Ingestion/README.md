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

## Indian stock quarterly history

`dbo.IndianStockQuarterlyFundamentals` stores the selected stocks' reported quarters.
The nightly Stage 2 refresh skips an empty selection. It does not expand the
selection with index constituents. For an existing database see the
[cutover instructions](../../docs/broker-login.md).

The existing throttled Screener company-page fetch retains **all** actual dated
rows from its quarterly-results table, not just the latest comparison slots. Revenue,
operating profit and net profit are normalized from INR crore to absolute INR; EPS
is rupees/share. Consolidated/standalone basis and provider URL are kept on each row.
TTM, annual/half-year headings, unsupported date labels, future columns and rows
without an actual financial amount are excluded. `ReportedAt` stays null unless a
source provides an actual reporting date; earnings-event dates and estimates never
become financial quarter ends or reported EPS history. Missing year-ago quarters
remain missing.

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

### Focused tests

```powershell
cd src\MarketEdge.Ingestion
python -m unittest -q test_quarterly_fundamentals test_stage4_history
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
