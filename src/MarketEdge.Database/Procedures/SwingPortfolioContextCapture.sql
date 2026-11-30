CREATE PROCEDURE [dbo].[SwingPortfolioContextCapture]
    @Market NVARCHAR(10), @SessionDate DATE, @ExchangeCloseUtc DATETIME2(0),
    @BarsFinalizedUtc DATETIME2(0), @CutoffUtc DATETIME2(0),
    @Stage2RunId INT, @TechnicalRunId INT, @FundamentalRunId INT,
    @Blocker VARCHAR(80) OUTPUT, @Digest VARCHAR(64) OUTPUT,
    @Summary NVARCHAR(MAX) OUTPUT, @Payload NVARCHAR(MAX) OUTPUT,
    @IncludePayload BIT = 0, @AdditionalBarTickers NVARCHAR(MAX) = N'[]',
    @UseAvailableData BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SELECT @Blocker = NULL, @Digest = NULL, @Summary = NULL, @Payload = NULL;

    DECLARE @Zone SYSNAME = CASE WHEN @Market = 'india' THEN 'India Standard Time' ELSE 'Eastern Standard Time' END;
    IF @Market IS NULL OR @Market NOT IN ('india', 'us') OR @SessionDate IS NULL OR @CutoffUtc IS NULL
        OR @CutoffUtc > SYSUTCDATETIME()
        OR (@UseAvailableData = 1 AND @SessionDate > CONVERT(DATE, @CutoffUtc AT TIME ZONE 'UTC' AT TIME ZONE @Zone))
        OR (@UseAvailableData = 0 AND (
            @ExchangeCloseUtc IS NULL OR @BarsFinalizedUtc IS NULL OR @Stage2RunId IS NULL
            OR @TechnicalRunId IS NULL OR @FundamentalRunId IS NULL
            OR @ExchangeCloseUtc > @BarsFinalizedUtc OR @BarsFinalizedUtc > @CutoffUtc
            OR @CutoffUtc > DATEADD(hour, 24, @ExchangeCloseUtc)
            OR CONVERT(DATE, @ExchangeCloseUtc AT TIME ZONE 'UTC' AT TIME ZONE @Zone) <> @SessionDate))
    BEGIN
        SET @Blocker = 'invalid_session_cutoff';
        RETURN;
    END;

    DECLARE @LatestStage2RunId INT, @Week NVARCHAR(10), @StageCompleted DATETIME2,
        @FundamentalStart DATETIME2, @TechnicalStart DATETIME2,
        @IsoWeek INT = DATEPART(ISO_WEEK, @SessionDate), @IsoYear INT = YEAR(@SessionDate);
    IF MONTH(@SessionDate) = 1 AND @IsoWeek > 50 SET @IsoYear -= 1;
    IF MONTH(@SessionDate) = 12 AND @IsoWeek = 1 SET @IsoYear += 1;
    SELECT TOP (1) @LatestStage2RunId = Id, @Week = WeekNumber, @StageCompleted = CompletedAt
    FROM dbo.JobRuns WHERE Market = @Market AND JobType = 'stage2_analysis' AND Status = 'completed'
        AND CompletedAt BETWEEN StartedAt AND @CutoffUtc
    ORDER BY CompletedAt DESC, Id DESC;
    IF @LatestStage2RunId IS NULL
    BEGIN
        SET @Blocker = 'completed_source_runs_required';
        RETURN;
    END;
    IF @UseAvailableData = 1 SET @Stage2RunId = @LatestStage2RunId;
    ELSE IF @Stage2RunId <> @LatestStage2RunId
    BEGIN
        SET @Blocker = 'stage2_run_not_latest_at_cutoff';
        RETURN;
    END;

    IF @UseAvailableData = 0
    BEGIN
        SELECT @FundamentalStart = StartedAt FROM dbo.JobRuns WHERE Id = @FundamentalRunId AND Market = @Market
            AND JobType = 'fundamentals' AND Status = 'completed' AND StartedAt >= @StageCompleted
            AND StartedAt >= @BarsFinalizedUtc
            AND CompletedAt BETWEEN StartedAt AND @CutoffUtc;
        SELECT @TechnicalStart = StartedAt FROM dbo.JobRuns WHERE Id = @TechnicalRunId AND Market = @Market
            AND JobType = 'scanner' AND Status = 'completed' AND StartedAt >= @StageCompleted
            AND StartedAt >= @BarsFinalizedUtc
            AND CompletedAt BETWEEN StartedAt AND @CutoffUtc;
    END;
    IF @Week IS NULL OR @Week NOT LIKE '[0-9][0-9][0-9][0-9]-W[0-9][0-9]'
        OR TRY_CONVERT(INT, RIGHT(@Week, 2)) NOT BETWEEN 1 AND 53
        OR (@UseAvailableData = 0 AND (@Week > CONCAT(@IsoYear, '-W', RIGHT(CONCAT('0', @IsoWeek), 2))
            OR @FundamentalStart IS NULL OR @TechnicalStart IS NULL))
    BEGIN
        SET @Blocker = 'completed_source_runs_required';
        RETURN;
    END;

    SELECT Symbol AS Ticker, CompanyName, SectorName, Classification, IsStage2,
        WeeksInStage2, RSScore, RSRank, MomentumScore, WeekNumber, Quadrant, ADClassification, ADRatio
    INTO #Stage FROM dbo.SwingPortfolioContextStage2 WHERE Market = @Market AND RunId = @Stage2RunId;
    IF NOT EXISTS (SELECT 1 FROM #Stage) OR EXISTS (
        SELECT 1 FROM #Stage WHERE WeekNumber <> @Week OR LEN(Ticker) = 0 OR LEN(Ticker) > 30)
        OR EXISTS (SELECT 1 FROM #Stage GROUP BY Ticker HAVING COUNT(*) > 1)
    BEGIN
        SET @Blocker = 'invalid_stage2_source';
        RETURN;
    END;
    CREATE UNIQUE CLUSTERED INDEX IX_SwingStage ON #Stage(Ticker);
    DECLARE @UniverseCount INT = (SELECT COUNT(*) FROM #Stage WHERE IsStage2 = 1);
    IF @UniverseCount > 10000
    BEGIN
        SET @Blocker = 'stage2_universe_budget_exceeded';
        RETURN;
    END;

    IF @AdditionalBarTickers IS NULL OR ISJSON(@AdditionalBarTickers, ARRAY) <> 1
        OR (SELECT COUNT(*) FROM OPENJSON(@AdditionalBarTickers)) > 250
        OR EXISTS (SELECT 1 FROM OPENJSON(@AdditionalBarTickers)
            WHERE [type] <> 1 OR LEN([value]) NOT BETWEEN 1 AND 30 OR TRIM([value]) <> [value])
    BEGIN
        SET @Blocker = 'invalid_additional_bar_tickers';
        RETURN;
    END;
    SELECT Ticker INTO #BarUniverse FROM #Stage WHERE IsStage2 = 1
        UNION SELECT CONVERT(NVARCHAR(30), [value]) FROM OPENJSON(@AdditionalBarTickers);
    CREATE UNIQUE CLUSTERED INDEX IX_SwingBarUniverse ON #BarUniverse(Ticker);

    SELECT s.Ticker, b.BarDate, b.[Open], b.High, b.Low, b.[Close], b.Volume
    INTO #Bars
    FROM #BarUniverse s CROSS APPLY (
        SELECT TOP (200) BarDate, [Open], High, Low, [Close], Volume
        FROM dbo.SwingPortfolioContextBars b
        WHERE b.Market = @Market AND b.Ticker = s.Ticker AND b.BarDate <= @SessionDate
        ORDER BY b.BarDate DESC
    ) b;
    CREATE UNIQUE CLUSTERED INDEX IX_SwingBars ON #Bars(Ticker, BarDate);
    IF @UseAvailableData = 0 AND EXISTS (
        SELECT 1 FROM #BarUniverse s WHERE NOT EXISTS (
            SELECT 1 FROM #Bars b WHERE b.Ticker = s.Ticker AND b.BarDate = @SessionDate
                AND b.[Open] > 0 AND b.[Close] > 0 AND b.Low > 0 AND b.Volume >= 0
                AND b.High >= b.[Open] AND b.High >= b.[Close]
                AND b.Low <= b.[Open] AND b.Low <= b.[Close]))
    BEGIN
        SET @Blocker = 'final_session_bar_missing_or_invalid';
        RETURN;
    END;

    SELECT h.Id, h.ScannerName, h.ScanDate, h.Symbol AS Ticker, h.ClosePrice, h.DayChangePct,
        h.Volume, h.RelVolume, h.RsRating,
        CASE WHEN LEN(h.TriggerDetails) <= 2048 AND ISJSON(h.TriggerDetails) = 1
            THEN h.TriggerDetails END AS TriggerDetails,
        CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', h.TriggerDetails), 2) AS TriggerDigest,
        h.RunId
    INTO #Hits FROM dbo.SwingPortfolioContextScans h
    JOIN dbo.SwingPortfolioContextScannerCatalog c ON c.Market = @Market AND c.ScannerName = h.ScannerName
    JOIN #Stage s ON s.Ticker = h.Symbol AND s.IsStage2 = 1
    WHERE h.Market = @Market AND h.ScanDate = @SessionDate AND h.CreatedAt <= @CutoffUtc
        AND (@UseAvailableData = 1 OR (h.RunId = @TechnicalRunId AND h.CreatedAt >= @TechnicalStart));
    CREATE CLUSTERED INDEX IX_SwingHits ON #Hits(Ticker, ScannerName);

    -- One active idea per ticker, with side taken from the worker's existing confidence logic.
    -- The exact run's refresh window is mandatory; an older active row is not a new scan result.
    SELECT s.Ticker, i.EarningsDate, i.UpdatedAt, i.EpsBeatPct, i.OpmExpansionYoyPct,
        i.OperatingProfitExpansionYoyPct, i.LatestRatingDate, i.LatestRatingGrade, i.LatestRatingAction,
        i.TargetMeanPrice, i.FundamentalConfidence, i.TechnicalConfidence, i.OverallConfidence,
        JSON_VALUE(CASE WHEN ISJSON(i.ConfidenceRationaleJson) = 1 THEN i.ConfidenceRationaleJson END, '$.side') AS Side,
        CAST(CASE WHEN EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(i.ConfidenceRationaleJson) = 1
            THEN i.ConfidenceRationaleJson END) WHERE [key] = 'side' AND [type] IN (0, 1))
            THEN 1 ELSE 0 END AS BIT) AS HasSideEvidence,
        CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', i.ConfidenceRationaleJson), 2) AS RationaleDigest
    INTO #Ideas FROM #Stage s CROSS APPLY (
        SELECT TOP (1) i.* FROM dbo.SwingPortfolioContextFundamentals i
        WHERE i.Market = @Market AND i.Ticker = s.Ticker AND i.IsStale = 0
            AND i.EarningsDate <= @SessionDate AND (i.LatestRatingDate IS NULL OR i.LatestRatingDate <= @SessionDate)
            AND i.CapturedAt <= @CutoffUtc AND i.UpdatedAt <= @CutoffUtc
            AND (@UseAvailableData = 1 OR i.UpdatedAt >= @FundamentalStart)
        ORDER BY i.EarningsDate DESC
    ) i WHERE s.IsStage2 = 1;
    CREATE UNIQUE CLUSTERED INDEX IX_SwingIdeas ON #Ideas(Ticker);
    IF @UseAvailableData = 0 AND EXISTS (SELECT 1 FROM #Ideas WHERE HasSideEvidence = 0 OR Side NOT IN ('long', 'short', 'neutral'))
    BEGIN
        SET @Blocker = 'fundamental_side_unverified';
        RETURN;
    END;

    DECLARE @Universe NVARCHAR(MAX) = (SELECT Ticker FROM #Stage WHERE IsStage2 = 1 ORDER BY Ticker FOR JSON PATH);
    DECLARE @UniverseDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', COALESCE(@Universe, N'[]')), 2);
    DECLARE @BarUniverse NVARCHAR(MAX) = (SELECT Ticker FROM #BarUniverse ORDER BY Ticker FOR JSON PATH);
    DECLARE @BarUniverseDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', COALESCE(@BarUniverse, N'[]')), 2);
    DECLARE @BarDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
        (SELECT * FROM #Bars ORDER BY Ticker, BarDate FOR JSON PATH, INCLUDE_NULL_VALUES)), 2);
    -- The certified v1 contract binds only its original projection. New weekly labels are planner evidence.
    DECLARE @StageDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
        CASE WHEN @UseAvailableData = 1 THEN (SELECT * FROM #Stage ORDER BY Ticker FOR JSON PATH, INCLUDE_NULL_VALUES)
        ELSE (SELECT Ticker, CompanyName, SectorName, Classification, IsStage2, WeeksInStage2, RSScore, RSRank,
            MomentumScore, WeekNumber FROM #Stage ORDER BY Ticker FOR JSON PATH, INCLUDE_NULL_VALUES) END), 2);
    DECLARE @ScanDigest VARCHAR(64) = CASE WHEN @UseAvailableData = 1
        THEN CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
            (SELECT * FROM #Hits ORDER BY Ticker, ScannerName, Id FOR JSON PATH, INCLUDE_NULL_VALUES)), 2)
        ELSE CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
            (SELECT Id, ScannerName, ScanDate, Ticker, ClosePrice, DayChangePct, Volume, RelVolume, RsRating,
                TriggerDetails, TriggerDigest FROM #Hits ORDER BY Ticker, ScannerName, Id FOR JSON PATH, INCLUDE_NULL_VALUES)), 2) END;
    DECLARE @IdeaDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
        (SELECT * FROM #Ideas ORDER BY Ticker FOR JSON PATH, INCLUDE_NULL_VALUES)), 2);
    DECLARE @FundamentalHitCount INT = (SELECT COUNT(*) FROM #Ideas WHERE Side = 'long');
    DECLARE @FundamentalHitDigest VARCHAR(64) = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256',
        COALESCE((SELECT Ticker FROM #Ideas WHERE Side = 'long' ORDER BY Ticker FOR JSON PATH), N'[]')), 2);
    -- Empty FOR JSON result behavior differs by query shape; use an explicit empty component.
    SET @Digest = CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', CONCAT(
        CASE WHEN @UseAvailableData = 1 THEN 'swing-available/v1|' ELSE 'swing-context/v1|' END, @Market, '|',
        CONVERT(CHAR(10), @SessionDate, 23), '|', CONVERT(CHAR(19), @ExchangeCloseUtc, 126), '|',
        CONVERT(CHAR(19), @BarsFinalizedUtc, 126), '|', CASE WHEN @UseAvailableData = 0 THEN CONVERT(CHAR(19), @CutoffUtc, 126) END, '|',
        @Stage2RunId, '|', @TechnicalRunId, '|', @FundamentalRunId, '|', @StageDigest, '|',
        @BarUniverseDigest, '|', @BarDigest, '|', @ScanDigest, '|', @IdeaDigest)), 2);
    SET @Summary = (SELECT @Stage2RunId AS stage2RunId, @Week AS stage2Week,
        @UniverseCount AS universeCount, @UniverseDigest AS universeDigest,
        @BarUniverseDigest AS barUniverseDigest,
        @Digest AS sourceDigest, @BarDigest AS barDigest, @StageDigest AS stage2Digest,
        @FundamentalHitCount AS fundamentalHitCount, @FundamentalHitDigest AS fundamentalHitDigest,
        JSON_QUERY((SELECT c.ScannerName AS name,
            (SELECT COUNT(*) FROM #Hits h WHERE h.ScannerName = c.ScannerName) AS hitCount,
            CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', COALESCE((SELECT h.Ticker FROM #Hits h
                WHERE h.ScannerName = c.ScannerName ORDER BY h.Ticker FOR JSON PATH), N'[]')), 2) AS hitDigest
            FROM dbo.SwingPortfolioContextScannerCatalog c
            WHERE c.Market = @Market ORDER BY c.ScannerName FOR JSON PATH)) AS scanners
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
    IF @IncludePayload = 0 RETURN;

    SELECT s.Ticker INTO #Eligible FROM #Stage s LEFT JOIN #Ideas i ON i.Ticker = s.Ticker
    WHERE s.IsStage2 = 1 AND (i.Side = 'long' OR EXISTS (SELECT 1 FROM #Hits h WHERE h.Ticker = s.Ticker));
    CREATE UNIQUE CLUSTERED INDEX IX_SwingEligible ON #Eligible(Ticker);
    IF (SELECT COUNT(*) FROM #Eligible) > 2000
    BEGIN
        SET @Blocker = 'candidate_context_budget_exceeded';
        RETURN;
    END;

    SELECT b.EntryScanner, COUNT(*) AS SampleCount, COUNT(CASE WHEN b.PnLPct > 0 THEN 1 END) AS Wins,
        AVG(b.PnLPct) AS AverageReturnPct
    INTO #Perf FROM dbo.SwingPortfolioContextBreakouts b
    JOIN dbo.SwingPortfolioContextScannerCatalog c ON c.Market = @Market AND c.ScannerName = b.EntryScanner
    WHERE b.Market = @Market AND b.Direction = 'long' AND b.ExitAt BETWEEN b.EntryAt AND @CutoffUtc
        AND b.PnLPct IS NOT NULL GROUP BY b.EntryScanner;

    SET @Payload = (SELECT
        JSON_QUERY((SELECT s.Ticker, r.BarDate,
            CASE WHEN r.[Open] > 0 AND r.[Close] > 0 AND r.Low > 0 AND r.Volume >= 0
                AND r.High >= r.[Open] AND r.High >= r.[Close] AND r.Low <= r.[Open] AND r.Low <= r.[Close]
                THEN r.[Close] END AS [Close]
            FROM #BarUniverse s CROSS APPLY (SELECT TOP (CASE WHEN @UseAvailableData = 1 THEN 11 ELSE 10 END)
                b.BarDate, b.[Open], b.High, b.Low, b.[Close], b.Volume
                FROM #Bars b WHERE b.Ticker = s.Ticker ORDER BY b.BarDate DESC) r
            WHERE NOT EXISTS (SELECT 1 FROM #Eligible e WHERE e.Ticker = s.Ticker)
            ORDER BY s.Ticker, r.BarDate FOR JSON PATH)) AS additionalCloses,
        JSON_QUERY((SELECT e.Ticker, s.CompanyName, s.SectorName,
            JSON_QUERY((SELECT @Stage2RunId AS RunId, s.WeekNumber, s.Classification,
                s.WeeksInStage2, s.RSScore, s.RSRank, s.MomentumScore,
                CASE WHEN @UseAvailableData = 1 THEN s.Quadrant END AS Quadrant,
                CASE WHEN @UseAvailableData = 1 THEN s.ADClassification END AS ADClassification,
                CASE WHEN @UseAvailableData = 1 THEN s.ADRatio END AS ADRatio
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS Stage2,
            JSON_QUERY((SELECT b.BarDate, b.[Open], b.High, b.Low, b.[Close], b.Volume FROM #Bars b
                WHERE b.Ticker = e.Ticker ORDER BY b.BarDate FOR JSON PATH)) AS Bars,
            JSON_QUERY((SELECT h.Id, h.RunId, h.ScanDate, h.ScannerName, h.ClosePrice,
                h.DayChangePct, h.Volume, h.RelVolume, h.RsRating, h.TriggerDetails,
                p.SampleCount, p.Wins, p.AverageReturnPct
                FROM #Hits h LEFT JOIN #Perf p ON p.EntryScanner = h.ScannerName
                WHERE h.Ticker = e.Ticker ORDER BY h.ScannerName FOR JSON PATH)) AS ScannerMatches,
            JSON_QUERY((SELECT TOP (1) @FundamentalRunId AS RunId, i.EarningsDate, i.UpdatedAt, i.Side,
                i.EpsBeatPct, i.OpmExpansionYoyPct, i.OperatingProfitExpansionYoyPct, i.LatestRatingDate,
                i.LatestRatingGrade, i.LatestRatingAction, i.TargetMeanPrice, i.FundamentalConfidence,
                i.TechnicalConfidence, i.OverallConfidence FROM #Ideas i WHERE i.Ticker = e.Ticker
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS Fundamental,
            JSON_QUERY((SELECT TOP (3) n.Id, n.TradeType, n.ScanDate, n.LastClose, n.PivotPrice,
                n.DistancePct, n.RelVolume, n.VolumeConfirmed, n.ScannerHitCount
                FROM dbo.SwingPortfolioContextNearPivots n WHERE n.Market = @Market AND n.Ticker = e.Ticker
                    AND n.Direction = 'long' AND n.ScanDate = @SessionDate AND n.UpdatedAt <= @CutoffUtc
                ORDER BY n.UpdatedAt DESC, n.Id DESC FOR JSON PATH)) AS NearBreakout,
            JSON_QUERY((SELECT TOP (3) b.Id, b.TradeType, b.EntryScanner, b.EntryAt, b.EntryPrice,
                CASE WHEN b.ExitAt <= @CutoffUtc THEN b.ExitAt END AS ExitAt,
                CASE WHEN b.ExitAt <= @CutoffUtc THEN b.PnLPct END AS PnLPct, b.ConfidenceScore
                FROM dbo.SwingPortfolioContextBreakouts b WHERE b.Market = @Market AND b.Ticker = e.Ticker
                    AND b.Direction = 'long' AND b.EntryAt BETWEEN DATEADD(day, -60, @CutoffUtc) AND @CutoffUtc
                ORDER BY b.EntryAt DESC, b.Id DESC FOR JSON PATH)) AS Breakout,
            JSON_QUERY((SELECT TOP (1) a.Id, a.WeekNumber, a.SchemaVersion, a.SkillVersion, a.Model, a.UpdatedAt,
                JSON_VALUE(CASE WHEN ISJSON(a.AnalysisJson) = 1 THEN a.AnalysisJson END, '$.valuation.assessment') AS Assessment,
                TRY_CONVERT(DECIMAL(18,4), JSON_VALUE(CASE WHEN ISJSON(a.AnalysisJson) = 1 THEN a.AnalysisJson END,
                    '$.valuation.intrinsicValueLow')) AS IntrinsicValueLow,
                TRY_CONVERT(DECIMAL(18,4), JSON_VALUE(CASE WHEN ISJSON(a.AnalysisJson) = 1 THEN a.AnalysisJson END,
                    '$.valuation.intrinsicValueHigh')) AS IntrinsicValueHigh
                FROM dbo.AiStockAnalysisResults a WHERE a.Market = @Market AND a.Ticker = e.Ticker
                    AND a.UpdatedAt <= @CutoffUtc
                ORDER BY a.UpdatedAt DESC, a.Id DESC FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS StockAi
            FROM #Eligible e JOIN #Stage s ON s.Ticker = e.Ticker ORDER BY e.Ticker FOR JSON PATH)) AS candidates
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
END;
