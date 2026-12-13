-- Read-only Swing paper-trading retrospective for one portfolio and the prior 7 days.
-- Set @PortfolioId before running. Times use UTC; Session is the exchange-local date.
DECLARE @PortfolioId UNIQUEIDENTIFIER = NULL;
DECLARE @ThroughUtc DATETIMEOFFSET = SYSUTCDATETIME();
DECLARE @FromUtc DATETIMEOFFSET = DATEADD(DAY, -7, @ThroughUtc);

IF @PortfolioId IS NULL
    THROW 51000, 'Set @PortfolioId to the target paper portfolio before running this report.', 1;

-- Each receipt is one committed per-candle evaluation. Missed candles have no receipt.
SELECT
    t.Session,
    t.At AS RecordedAtUtc,
    t.WindowStart AS CandleEndUtc,
    t.Slot,
    t.RequestId AS RunId,
    a.Kind,
    a.Reason,
    a.Ticker,
    a.Quantity,
    a.Price,
    a.Stop,
    a.AllocationPct,
    a.AllocationCapPct,
    a.PlannedRiskPct
FROM portfolio.Ticks AS t
OUTER APPLY OPENJSON(
    CASE WHEN ISJSON(t.ResultJson) = 1 THEN t.ResultJson ELSE N'{}' END,
    '$.Actions'
)
WITH (
    Kind NVARCHAR(16) '$.Kind',
    Reason NVARCHAR(64) '$.Reason',
    Ticker NVARCHAR(80) '$.Ticker',
    Quantity INT '$.Quantity',
    Price DECIMAL(19,6) '$.Price',
    Stop DECIMAL(19,6) '$.Stop',
    AllocationPct DECIMAL(19,6) '$.AllocationPct',
    AllocationCapPct DECIMAL(19,6) '$.AllocationCapPct',
    PlannedRiskPct DECIMAL(19,6) '$.PlannedRiskPct'
) AS a
WHERE t.PortfolioId = @PortfolioId
  AND t.At >= @FromUtc AND t.At < @ThroughUtc
ORDER BY t.At, a.Ticker, a.Kind;

-- Recorded fills and the planned loss at the original stop. This is not a guaranteed
-- maximum realized loss: gaps and close-based simulated exits can exceed the planned amount.
SELECT
    f.At AS FilledAtUtc,
    f.ObservedAt AS CandleEndUtc,
    f.Side,
    p.Ticker,
    f.Quantity,
    f.Price,
    f.Fee,
    f.Price * f.Quantity AS GrossNotional,
    p.EntryCost,
    p.InitialStop,
    CASE WHEN f.Side = N'buy'
         THEN CASE WHEN p.EntryCost - f.Quantity * (p.InitialStop - ROUND(p.InitialStop * 0.001, 6)) > 0
                   THEN p.EntryCost - f.Quantity * (p.InitialStop - ROUND(p.InitialStop * 0.001, 6))
                   ELSE 0 END
         ELSE NULL END AS PlannedLossAtInitialStop,
    p.Status,
    p.ClosedAt,
    p.RealizedPnl,
    p.Source
FROM portfolio.Fills AS f
JOIN portfolio.Positions AS p
  ON p.PortfolioId = f.PortfolioId AND p.Id = f.PositionId
WHERE f.PortfolioId = @PortfolioId
  AND f.At >= @FromUtc AND f.At < @ThroughUtc
  AND p.Origin = N'swing'
ORDER BY f.At, p.Ticker, f.Side;

-- Accepted plans and saved entry bands explain what was eligible to trigger.
SELECT
    plan.At AS PublishedAtUtc,
    plan.AsOfSession,
    plan.TargetSession,
    item.Ticker,
    item.Rank,
    item.Confidence,
    item.Trigger,
    item.MaxEntry,
    item.Stop,
    item.MaxQuantity,
    item.FirstSession,
    item.LastSession,
    item.Status,
    item.ReviewState,
    item.ReviewPriority
FROM portfolio.WatchlistItems AS item
JOIN portfolio.Plans AS plan
  ON plan.PortfolioId = item.PortfolioId AND plan.Id = item.PlanId
WHERE item.PortfolioId = @PortfolioId
  AND plan.At < @ThroughUtc
  AND plan.At >= DATEADD(DAY, -14, @FromUtc)
ORDER BY plan.At, item.ReviewPriority, item.Rank, item.Ticker;

-- Claimed morning/afternoon schedule jobs only; recurring candle checks are represented
-- by Ticks and native scheduler history, not by these one-off slot claims.
SELECT
    Session,
    Slot,
    DueAt AS DueAtUtc,
    StartedAt AS StartedAtUtc,
    FinishedAt AS FinishedAtUtc,
    Status,
    ErrorCode
FROM portfolio.SwingScheduleJobs
WHERE PortfolioId = @PortfolioId
  AND DueAt >= @FromUtc AND DueAt < @ThroughUtc
ORDER BY DueAt;

-- Context for failures and owner actions recorded by the API.
SELECT At AS RecordedAtUtc, Kind, Detail
FROM portfolio.Activity
WHERE PortfolioId = @PortfolioId
  AND At >= @FromUtc AND At < @ThroughUtc
ORDER BY At;

-- Historical Swing equity at each fill may not be reconstructible from these tables:
-- open-position marks are not persisted as a complete per-candle equity snapshot.
-- For new entries, Tick receipt fields AllocationPct, AllocationCapPct, and PlannedRiskPct
-- record the sizing at fill time.
