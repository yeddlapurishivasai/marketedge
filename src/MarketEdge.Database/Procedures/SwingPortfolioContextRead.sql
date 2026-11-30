CREATE PROCEDURE [dbo].[SwingPortfolioContextRead]
    @Market NVARCHAR(10), @SessionDate DATE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Close DATETIME2(0), @Final DATETIME2(0), @Cutoff DATETIME2(0),
        @Stage2 INT, @Technical INT, @Fundamental INT, @Expected VARCHAR(64),
        @Blocker VARCHAR(80), @Digest VARCHAR(64), @Summary NVARCHAR(MAX), @Payload NVARCHAR(MAX),
        @AdditionalBarTickers NVARCHAR(MAX);
    SELECT @Close = ExchangeCloseUtc, @Final = BarsFinalizedUtc, @Cutoff = CutoffUtc,
        @Stage2 = Stage2RunId, @Technical = TechnicalRunId,
        @Fundamental = FundamentalRunId, @Expected = SourceDigest,
        @AdditionalBarTickers = COALESCE(JSON_QUERY(ProofJson, '$.additionalBarTickers'), N'[]')
    FROM dbo.SwingPortfolioContextCertification WHERE Market = @Market AND SessionDate = @SessionDate;

    IF @Expected IS NULL
        SET @Blocker = 'session_not_certified';
    ELSE
    BEGIN
        EXEC dbo.SwingPortfolioContextCapture @Market, @SessionDate, @Close, @Final,
            @Cutoff, @Stage2, @Technical, @Fundamental, @Blocker OUTPUT, @Digest OUTPUT,
            @Summary OUTPUT, @Payload OUTPUT, @IncludePayload = 1, @AdditionalBarTickers = @AdditionalBarTickers;
        IF @Blocker IS NULL AND (@Digest IS NULL OR @Digest <> @Expected)
            SET @Blocker = 'certified_source_changed';
    END;

    SELECT CAST(CASE WHEN @Blocker IS NULL THEN 1 ELSE 0 END AS BIT) AS Ready, @Blocker AS Blocker,
        @Close AS ExchangeCloseUtc, @Final AS BarsFinalizedUtc, @Cutoff AS CutoffUtc,
        CASE WHEN @Blocker IS NULL THEN @Digest END AS SourceDigest,
        CASE WHEN @Blocker IS NULL THEN @Summary END AS Summary,
        CASE WHEN @Blocker IS NULL THEN @Payload END AS Payload;
END;
