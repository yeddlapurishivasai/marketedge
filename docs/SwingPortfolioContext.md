# Swing session data

The Claw planner reads `dbo.SwingPortfolioContextAvailable`, using the latest completed weekly
Stage 2 run and the stored data for the current trading session or latest session that has
opened. The usual run is after hours; an intraday call returns what is available and identifies
the current candle as provisional. Missing data does not block the rest of the session. A
provisional candle does not confirm a daily swing low or update a daily moving average.
Technical hits are scoped to the session date, and fundamental ideas are the latest active
ones available at the read cutoff. The planner still needs a weekly Stage 2 run and an exchange
calendar. A successful response may have zero candidates. A granted planner can fetch context
and publish a next-session watchlist for a non-archived Long Swing portfolio without an executor.
The watchlist does not bypass execution checks.
The API ranks candidates by agreement between technical and fundamental evidence, then relative
strength, and sends a shortlist sized to the model's prompt budget. The prompt reports both the
shortlist size and the number of available candidates. Publishing validates against that same
shortlist; an omitted ticker cannot be added by the model.

## Optional evidence certification

Certification is retained for separate audit and verification. It is not required for Claw
planning or execution. The API runtime needs `EXECUTE` on `dbo.SwingPortfolioContextAvailable`,
not on the certification import procedure. The legacy certified read described below remains
available to audit existing certifications.

`dbo.SwingPortfolioContextRead` is read-only. A certificate is market- and session-specific.
Without one, or if certified source rows change, that audit read reports not ready and returns
no candidates.

## Import workflow

Publish the SQL dacpac. An authorized operator or evidence producer must verify **independent** source records before importing: the exchange calendar and actual close (including shortened sessions), provider finalization of the stored daily bars and their chart history, Stage 2 coverage and session cutoff, each enabled long scanner's actual evaluation coverage and final hits (including no-hit records), and fundamental evaluations including no-idea outcomes. The producer must reconcile the certified Stage 2 ticker set against the completed ticker set for **each** required source, and reconcile the exact projected bar and hit data. A skipped ticker, scanner exception, or stale fundamental input is not a negative result. Do not generate proof from legacy job status, hit rows, or the SQL preview. The current legacy schedules do not automatically produce sufficient proof.

Use the worker helper, with an explicit `SWING_CERTIFICATION_SQL_CONNECTION_STRING` and exact database name:

```powershell
python src\MarketEdge.Worker\swing_portfolio_context_certify.py preview --database MarketEdge --manifest manifest.json
python src\MarketEdge.Worker\swing_portfolio_context_certify.py verify --database MarketEdge --manifest manifest.json
python src\MarketEdge.Worker\swing_portfolio_context_certify.py apply --database MarketEdge --manifest manifest.json
```

The manifest has these fields:

```json
{
  "market": "us",
  "sessionDate": "2026-07-02",
  "exchangeCloseUtc": "2026-07-02T20:00:00Z",
  "barsFinalizedUtc": "2026-07-02T20:10:00Z",
  "cutoffUtc": "2026-07-03T01:00:00Z",
  "stage2RunId": 101,
  "technicalRunId": 102,
  "fundamentalRunId": 103,
  "proof": {
    "version": "swing-certification/v1",
    "calendarRef": "audit-record/calendar",
    "barFinalizerRef": "audit-record/provider-final-bars",
    "stage2CoverageRef": "audit-record/stage2-full-run",
    "technicalCoverageRef": "audit-record/per-scanner-evaluations",
    "fundamentalCoverageRef": "audit-record/fundamental-evaluations",
    "sourceDigest": "<verified preview sourceDigest>",
    "finalizedBarUniverseDigest": "<verified preview barUniverseDigest>",
    "fundamentalUniverseDigest": "<verified preview universeDigest>",
    "fundamentalHitCount": 0,
    "fundamentalHitDigest": "<verified preview fundamentalHitDigest>",
    "technicalScanners": [
      { "name": "US_SETUP", "completedUniverseDigest": "<verified preview universeDigest>", "hitCount": 0, "hitDigest": "<verified preview scanner hitDigest>" }
    ]
  }
}
```

The scanner array above is illustrative; every name in the preview is required exactly once, with its independently verified count and hit membership. Ticker-set digests are SQL Server SHA-256 hashes of `NVARCHAR` (UTF-16LE) `FOR JSON PATH` arrays such as `[{"Ticker":"AAA"},{"Ticker":"BBB"}]`, sorted by ticker under the database collation; the empty set is `[]`. Add `proof.additionalBarTickers` (at most 250 tickers) to finalize bars for holdings outside current Stage 2. They receive SMA10 evidence but cannot qualify as candidates. Preview and verify must use the same ticker list. A preview is an **unsigned comparison snapshot**, never a certification. `verify` checks reconciled proof without writing; `apply` inserts once and rejects duplicate certificates. Review and remove a revoked or superseded certificate through controlled database administration before certifying again. Grant audit readers execution on `dbo.SwingPortfolioContextRead` and reserve import execution for the evidence operator. Audit references must be retrievable by operators and must not contain credentials.

Stage 2 runs once a week. Set `stage2RunId` to the latest completed Stage 2 run for the market as of the verified cutoff, ordered by completion time and then run ID. Its week may precede the session's ISO week. The preview reports the run ID and week it uses; a manifest naming another run is rejected as `stage2_run_not_latest_at_cutoff`. A weekly run completed after the cutoff does not invalidate an earlier session's certification.

The technical and fundamentals jobs must start after both session bar finalization and completion of the selected Stage 2 run, and finish by the verified cutoff (at most 24 hours after close). The technical job must produce one exact session's evidence, and long qualification uses the existing enabled scanner catalog and the worker's stored fundamental `side=long`. The certified digest pins these required records and the latest 200 stored bar rows for the covered Stage 2 universe. Advisory near pivots, breakouts and stored AI valuation are bounded, dated, optional and do not determine eligibility. Scanner performance uses the historical long breakout blotter's **closed** samples as of cutoff; no active trade returns or future exits are counted.

Candles use the same provider OHLC stored in the daily tables with no additional adjustment; `AdjClose` is not used. Price evidence and moving averages use that same basis. Candles are returned chronologically with the actual available count, and malformed prices are flagged rather than silently used. EMA20 is initialized with SMA20 over up to 200 bars; indicators stop at the most recent invalid row. Stop IDs include the pivot and its two-bar confirmation session. The source query rejects over-budget universes instead of silently selecting a partial list; transport-level paging and portfolio token budgets remain the caller's responsibility.
