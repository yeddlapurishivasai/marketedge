CREATE PROCEDURE [dbo].[SwingPortfolioContextAvailable]
    @Market NVARCHAR(10), @SessionDate DATE, @CutoffUtc DATETIME2(0),
    @AdditionalBarTickers NVARCHAR(MAX) = N'[]'
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Blocker VARCHAR(80), @Digest VARCHAR(64), @Summary NVARCHAR(MAX), @Payload NVARCHAR(MAX);
    EXEC dbo.SwingPortfolioContextCapture @Market, @SessionDate, NULL, NULL, @CutoffUtc, NULL, NULL, NULL,
        @Blocker OUTPUT, @Digest OUTPUT, @Summary OUTPUT, @Payload OUTPUT,
        @IncludePayload = 1, @AdditionalBarTickers = @AdditionalBarTickers, @UseAvailableData = 1;
    SELECT CAST(CASE WHEN @Blocker IS NULL THEN 1 ELSE 0 END AS BIT) AS Ready, @Blocker AS Blocker,
        @Digest AS SourceDigest, @Summary AS Summary, @Payload AS Payload;
END;
