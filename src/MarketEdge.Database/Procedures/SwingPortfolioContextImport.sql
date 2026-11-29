CREATE PROCEDURE [dbo].[SwingPortfolioContextImport]
    @Market NVARCHAR(10), @SessionDate DATE, @ExchangeCloseUtc DATETIME2(0),
    @BarsFinalizedUtc DATETIME2(0), @CutoffUtc DATETIME2(0),
    @Stage2RunId INT, @TechnicalRunId INT, @FundamentalRunId INT,
    @ProofJson NVARCHAR(MAX), @Apply BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ProofJson IS NULL OR DATALENGTH(@ProofJson) > 32768 OR ISJSON(@ProofJson, OBJECT) <> 1
        THROW 51000, 'A bounded, verified Swing evidence manifest is required.', 1;

    IF COALESCE(JSON_VALUE(@ProofJson, '$.version'), '') <> 'swing-certification/v1'
        OR NULLIF(TRIM(JSON_VALUE(@ProofJson, '$.calendarRef')), '') IS NULL
        OR NULLIF(TRIM(JSON_VALUE(@ProofJson, '$.barFinalizerRef')), '') IS NULL
        OR NULLIF(TRIM(JSON_VALUE(@ProofJson, '$.stage2CoverageRef')), '') IS NULL
        OR NULLIF(TRIM(JSON_VALUE(@ProofJson, '$.technicalCoverageRef')), '') IS NULL
        OR NULLIF(TRIM(JSON_VALUE(@ProofJson, '$.fundamentalCoverageRef')), '') IS NULL
        THROW 51001, 'Independent calendar, finalizer, Stage 2, technical and fundamental proof references are required.', 1;
    IF EXISTS (SELECT 1 FROM OPENJSON(@ProofJson) WHERE [key] = 'additionalBarTickers' AND [type] <> 4)
        THROW 51001, 'additionalBarTickers must be a JSON array when supplied.', 1;

    DECLARE @Blocker VARCHAR(80), @Digest VARCHAR(64), @Summary NVARCHAR(MAX), @Payload NVARCHAR(MAX),
        @AdditionalBarTickers NVARCHAR(MAX) = COALESCE(JSON_QUERY(@ProofJson, '$.additionalBarTickers'), N'[]');
    EXEC dbo.SwingPortfolioContextCapture @Market, @SessionDate, @ExchangeCloseUtc, @BarsFinalizedUtc,
        @CutoffUtc, @Stage2RunId, @TechnicalRunId, @FundamentalRunId, @Blocker OUTPUT, @Digest OUTPUT,
        @Summary OUTPUT, @Payload OUTPUT, @AdditionalBarTickers = @AdditionalBarTickers;
    IF @Blocker IS NOT NULL THROW 51002, @Blocker, 1;

    DECLARE @UniverseDigest VARCHAR(64) = JSON_VALUE(@Summary, '$.universeDigest');
    IF @Digest IS NULL OR @UniverseDigest IS NULL
        OR COALESCE(JSON_VALUE(@ProofJson, '$.sourceDigest'), '') <> @Digest
        OR COALESCE(JSON_VALUE(@ProofJson, '$.finalizedBarUniverseDigest'), '') <>
            COALESCE(JSON_VALUE(@Summary, '$.barUniverseDigest'), 'unavailable')
        OR COALESCE(JSON_VALUE(@ProofJson, '$.fundamentalUniverseDigest'), '') <> @UniverseDigest
        OR COALESCE(TRY_CONVERT(INT, JSON_VALUE(@ProofJson, '$.fundamentalHitCount')), -1) <>
            COALESCE(TRY_CONVERT(INT, JSON_VALUE(@Summary, '$.fundamentalHitCount')), -2)
        OR COALESCE(JSON_VALUE(@ProofJson, '$.fundamentalHitDigest'), '') <>
            COALESCE(JSON_VALUE(@Summary, '$.fundamentalHitDigest'), 'unavailable')
        THROW 51003, 'The independently verified source snapshot or completed ticker coverage does not match.', 1;

    DECLARE @Coverage TABLE (Name NVARCHAR(4000), CompletedUniverseDigest NVARCHAR(4000), HitCount INT, HitDigest NVARCHAR(4000));
    INSERT INTO @Coverage
    SELECT Name, CompletedUniverseDigest, TRY_CONVERT(INT, HitCount), HitDigest
    FROM OPENJSON(@ProofJson, '$.technicalScanners')
    WITH (Name NVARCHAR(4000) '$.name', CompletedUniverseDigest NVARCHAR(4000) '$.completedUniverseDigest',
        HitCount NVARCHAR(4000) '$.hitCount', HitDigest NVARCHAR(4000) '$.hitDigest');
    IF EXISTS (SELECT 1 FROM @Coverage WHERE Name IS NULL OR CompletedUniverseDigest IS NULL
        OR CompletedUniverseDigest <> @UniverseDigest OR HitCount IS NULL OR HitCount < 0 OR HitDigest IS NULL)
        OR EXISTS (SELECT 1 FROM @Coverage GROUP BY Name HAVING COUNT(*) > 1)
        OR EXISTS (
            SELECT Name, HitCount, HitDigest FROM @Coverage
            EXCEPT
            SELECT Name, HitCount, HitDigest FROM OPENJSON(@Summary, '$.scanners')
                WITH (Name NVARCHAR(50) '$.name', HitCount INT '$.hitCount', HitDigest NVARCHAR(64) '$.hitDigest'))
        OR EXISTS (
            SELECT Name, HitCount, HitDigest FROM OPENJSON(@Summary, '$.scanners')
                WITH (Name NVARCHAR(50) '$.name', HitCount INT '$.hitCount', HitDigest NVARCHAR(64) '$.hitDigest')
            EXCEPT
            SELECT Name, HitCount, HitDigest FROM @Coverage)
        THROW 51004, 'Every enabled long technical scanner must affirm complete coverage and exact hits, including zero.', 1;

    IF @Apply = 1
    BEGIN
        -- Append only; a mismatched or superseded source requires explicit operator remediation.
        INSERT INTO dbo.SwingPortfolioContextCertification (Market, SessionDate, ExchangeCloseUtc, BarsFinalizedUtc,
            CutoffUtc, Stage2RunId, TechnicalRunId, FundamentalRunId, SourceDigest, ProofJson)
        VALUES (@Market, @SessionDate, @ExchangeCloseUtc, @BarsFinalizedUtc, @CutoffUtc, @Stage2RunId,
            @TechnicalRunId, @FundamentalRunId, @Digest, @ProofJson);
    END;
    SELECT @Apply AS Imported, @Digest AS SourceDigest, @Summary AS Summary;
END;
