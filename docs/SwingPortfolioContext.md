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
After reconciling pending setups, Claw reads `GET /api/portfolios/{id}/agent/screen`.
`eligibleCount` equals the length of `candidates`: every newly eligible Stage 2 technical
or long fundamental hit appears, including those outside the former 150-row shortlist.
Waiting, held and already-used setups are excluded by the publication eligibility rules.
The screen has no candles or current watchlist. Its `portfolioBrief` contains the portfolio's
planning preferences (at most 4,000 UTF-16 code units), currency, paper cash balance,
number of open Swing positions and configured position cap. These are comparison hints,
not authority to trade. No holding or waiting roster is included in this brief.
Weekly `rs`, `rsRank`, `stage2Class`,
`quadrant`, `adClassification` and `adRatio` retain their source values, including nulls.

Daily summary fields use the last valid completed bar (`completedBarSession`):

- `ema10ExtensionPct`: signed percentage above/below completed EMA10.
- `pivotDistancePct`: `(nearest documented pivot − close) / close × 100`, using a
  positive near-breakout pivot from the same completed session; negative means above pivot.
- `stopDistancePct`: `(close − low) / close × 100`, using the most recent confirmed
  swing low below the completed close. This is a comparison metric, not a prescribed stop.
- `rangeContraction`: mean `(high − low) / close` over the most recent five bars,
  divided by its mean over the preceding ten. Below one means narrowing.
- `relVolume`: last completed volume divided by the mean of the preceding 20 bars.

Unknowns or unusable denominators stay null. The range, EMA and volume calculations
do not bridge invalid stored OHLCV rows or include the provisional session candle.

Under the same `/agent` prefix, `POST /finalists` accepts `{snapshotId,tickers}` and
returns full charts for precisely those 0–10 distinct eligible tickers, in the requested
order. `POST /finalists/submit` takes `{snapshotId,tickers,selection}`, where `selection`
is the existing selection object with the same snapshot ID. Only picks in that finalist
scope can publish. Both stages recheck portfolio grants, session, source and revision.
Pass the same optional `scheduledSession=YYYY-MM-DD` throughout, including reservation
and submit; this is the completed evidence session, not the next session. Nonempty
screens require a matching `POST /screen/reserve` permit before finalist context or
publication. Empty screens may publish zero new picks without reserving or calling a
model. Reads of an already accepted run return `acceptedPlan` instead of candidates.
The former public `/context` and `/plan` routes are retired.

**Manual force preview** is a research-only alternative when an accepted plan already
exists for the current target. `GET /agent/preview/screen` returns the normal eligible
screen plus `preview: true` and `acceptedPlanId`; it never returns the old selections
as candidates. Its snapshot binds the accepted plan, revision and fresh evidence and
cannot publish a plan. `POST /agent/preview/reserve` and `POST /agent/preview/finalists`
take the same bodies as their ordinary counterparts. Preview uses the **ordinary single
reservation per portfolio and target first**. With no accepted plan or no funding,
it returns `409`. No extra attempts are enabled by default.

For manual tests only, an operator may pre-provision up to two durable slots in
`portfolio.WatchlistPreviewTestTickets` for the specific portfolio, target and accepted
plan. The elevated profile for this retest is India Swing only: Claw checks both its
bound market and the returned screen market before reservation. Ordinary US previews
are unchanged. Clients cannot create or select tickets. Once the ordinary reservation exists,
the screen offers the lowest available slot. The opaque snapshot binds the ticket,
planner, accepted plan, portfolio revision and current evidence. Reserving consumes
exactly that slot, atomically with its audit entry, without altering the ordinary spend.
Only an extra ticket advertises `testMaxMicroUsd: 200000` on its preview screen and
returns a matching $0.20 grant on reservation; ordinary runs and base previews keep
their $0.15 cap. Two slots authorize at most $0.40 extra. A failed or uncertain run never refunds the ticket:
repeating the same snapshot returns `409`, not the next ticket. The same planner can
read scoped finalist detail for that consumed snapshot while it is still current.
Normal runs and publication cannot spend these slots. After a successful reservation, use its snapshot
directly for finalists; don't restart the screen. An empty preview can finish without
reserving. Preview rejects `scheduledSession`, does not reconcile waiting setups, and
has no submit route. It changes no trading state; only reservation and audit writes
are possible.

For each supplied India or US candidate, `technical.stage2` carries the stock's stored
`quadrant`, `adClassification`, `adRatio` and `classification` from that same weekly run.
Missing values remain null. Foundry weighs alignment or Stage 2 re-entry alongside the
daily setup and records its judgement in the thesis. These labels do not change the
screen eligibility or execution rules. The optional certified v1
audit retains its original field and digest contract.

`movingAverages.ema10` is seeded from ten completed daily closes and smoothed with
`2/11` over the available valid history (up to 200 bars). `ema10AsOf` and
`ema10ReferenceClose` identify the last completed bar used. `closeVsEma10Pct`
is the signed percentage above/below the unrounded EMA. A provisional candle is excluded;
an invalid row breaks history, and fewer than ten usable bars leave these fields null.
The model considers both this distance and the proposed entry band's distance for its
comparative thesis. Neither eligibility nor the execution stop/trailing rule changes.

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
