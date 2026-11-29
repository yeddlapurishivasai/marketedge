CREATE PROCEDURE [portfolio].[ImportExchangeSessions]
    @Sessions NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @Sessions IS NULL OR ISJSON(@Sessions, ARRAY) <> 1
        THROW 51000, 'Expected a JSON array of verified exchange sessions.', 1;

    DECLARE @Rows TABLE (
        Market NVARCHAR(8) NOT NULL,
        [Date] DATE NOT NULL,
        [Open] DATETIMEOFFSET NOT NULL,
        [Close] DATETIMEOFFSET NOT NULL,
        [Source] NVARCHAR(200) NOT NULL,
        PRIMARY KEY (Market, [Date])
    );
    INSERT @Rows (Market, [Date], [Open], [Close], [Source])
    SELECT Market, [Date], [Open], [Close], [Source]
    FROM OPENJSON(@Sessions) WITH (
        Market NVARCHAR(8) 'strict $.market', [Date] DATE 'strict $.date',
        [Open] DATETIMEOFFSET 'strict $.open', [Close] DATETIMEOFFSET 'strict $.close',
        [Source] NVARCHAR(200) 'strict $.source'
    );
    IF @@ROWCOUNT NOT BETWEEN 1 AND 1000
        THROW 51001, 'Provide 1 to 1000 verified sessions.', 1;
    IF EXISTS (
        SELECT 1 FROM @Rows
        WHERE Market NOT IN (N'india', N'us') OR LEN(TRIM([Source])) = 0
          OR DATEDIFF(MINUTE, [Open], [Close]) < 65
          OR DATEDIFF(MINUTE, [Open], [Close]) > 720
          OR CONVERT(DATE, [Open] AT TIME ZONE
                CASE WHEN Market = N'india' THEN 'India Standard Time' ELSE 'Eastern Standard Time' END) <> [Date]
          OR CONVERT(DATE, [Close] AT TIME ZONE
                CASE WHEN Market = N'india' THEN 'India Standard Time' ELSE 'Eastern Standard Time' END) <> [Date]
    )
        THROW 51002, 'Invalid market, exchange-local date, time bounds, or source.', 1;

    BEGIN TRANSACTION;
    MERGE [portfolio].[ExchangeSessions] WITH (HOLDLOCK) AS target
    USING @Rows AS input ON target.Market = input.Market AND target.[Date] = input.[Date]
    WHEN MATCHED AND (target.[Open] <> input.[Open] OR target.[Close] <> input.[Close] OR target.[Source] <> input.[Source])
        THEN UPDATE SET [Open] = input.[Open], [Close] = input.[Close], [Source] = input.[Source], [VerifiedAt] = SYSDATETIMEOFFSET()
    WHEN NOT MATCHED BY TARGET THEN INSERT (Market, [Date], [Open], [Close], [Source], [VerifiedAt])
        VALUES (input.Market, input.[Date], input.[Open], input.[Close], input.[Source], SYSDATETIMEOFFSET());
    COMMIT TRANSACTION;
END;
