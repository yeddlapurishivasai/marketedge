-- Manual only. Stop the old API, worker and ingestion writers, drain jobs, back up,
-- then publish the additive DACPAC without dropping objects missing from source.
-- Run a reviewed copy in three separate passes: PREVIEW, PRESERVE, then CLEANUP.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Mode varchar(16) = 'PREVIEW',
        @ExpectedServer sysname = N'',
        @ExpectedDatabase sysname = N'',
        @BackupVerified bit = 0,
        @WritersStopped bit = 0,
        @DiscardUnboundLogins bit = 0,
        @ConfirmDrop nvarchar(64) = N'';

SELECT @@SERVERNAME AS TargetServer, DB_NAME() AS TargetDatabase, @Mode AS RequestedMode;
IF @@TRANCOUNT <> 0 OR DB_ID() <= 4 OR ISNULL(@Mode,'') NOT IN ('PREVIEW','PRESERVE','CLEANUP')
    THROW 51000, 'Use a standalone session, user database and valid mode.', 1;
IF @Mode <> 'PREVIEW' AND (@@SERVERNAME IS NULL OR ISNULL(@ExpectedServer,N'') <> @@SERVERNAME
    OR ISNULL(@ExpectedDatabase,N'') <> DB_NAME() OR ISNULL(@BackupVerified,0) <> 1 OR ISNULL(@WritersStopped,0) <> 1)
    THROW 51001, 'Confirm exact target, verified backup and stopped writers.', 1;
IF @Mode = 'CLEANUP' AND ISNULL(@ConfirmDrop,N'') <> N'DROP VERIFIED INDEX OPTIONS DATA'
    THROW 51002, 'Explicit cleanup confirmation is required.', 1;
IF SCHEMA_ID(N'options') IS NULL
BEGIN
    PRINT 'No legacy options schema. No action taken.';
    RETURN;
END;
IF OBJECT_ID(N'dbo.BrokerAccounts', N'U') IS NULL OR OBJECT_ID(N'dbo.IndianStockQuarterlyFundamentals', N'U') IS NULL
    OR OBJECT_ID(N'dbo.JobRuns', N'U') IS NULL
    THROW 51003, 'Publish the replacement DACPAC first.', 1;

DECLARE @Expected TABLE (Name sysname PRIMARY KEY);
INSERT @Expected VALUES
    ('AiSelections'), ('BrokerConnections'), ('ConstituentValuationSnapshots'), ('DerivativeInstruments'),
    ('ExchangeSessions'), ('ForecastOutcomes'), ('ForecastRuns'), ('IndexAnalysisRuns'),
    ('IndexConstituentHistory'), ('IndexMembershipHistory'), ('IndexMembershipSources'), ('IndexPeHistory'),
    ('IndexPeSources'), ('IndexPricingObservations'), ('IndexValuationObservations'), ('InstrumentQuoteSnapshots'),
    ('MarketIndices'), ('MarketSnapshotBatches'), ('OptionChainSnapshots'), ('StockQuarterlyFundamentals'),
    ('StrangleRuns'), ('StrangleStrategies'), ('StrategyLegs'), ('StrategyOutcomes'), ('StrategySuggestions');
DECLARE @Schema int = SCHEMA_ID(N'options');
IF EXISTS (SELECT Name FROM @Expected EXCEPT SELECT name FROM sys.tables WHERE schema_id = @Schema)
    OR EXISTS (SELECT name FROM sys.objects WHERE schema_id = @Schema AND parent_object_id = 0
               EXCEPT SELECT Name FROM @Expected)
    OR EXISTS (SELECT 1 FROM sys.triggers WHERE parent_id IN (SELECT object_id FROM sys.tables WHERE schema_id = @Schema))
    OR EXISTS (SELECT 1 FROM sys.foreign_keys f JOIN sys.tables t ON t.object_id = f.referenced_object_id
               WHERE t.schema_id = @Schema AND OBJECT_SCHEMA_NAME(f.parent_object_id) <> N'options')
    OR EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d
               WHERE (d.referenced_schema_name = N'options' OR OBJECT_SCHEMA_NAME(d.referenced_id) = N'options')
               AND OBJECT_SCHEMA_NAME(d.referencing_id) <> N'options')
    THROW 51004, 'Legacy objects or dependencies differ from the expected schema. Review manually.', 1;

BEGIN TRY
    BEGIN TRANSACTION;
    SELECT JobType, Status, COUNT_BIG(*) AS Jobs FROM dbo.JobRuns WITH (HOLDLOCK)
    WHERE JobType IN ('options_analysis','options_strangle') GROUP BY JobType, Status;
    IF EXISTS (SELECT 1 FROM dbo.JobRuns WHERE JobType IN ('options_analysis','options_strangle')
               AND Status IN ('queued','running'))
        OR EXISTS (SELECT 1 FROM [options].ForecastRuns WITH (HOLDLOCK) WHERE Status IN ('queued','running'))
        OR EXISTS (SELECT 1 FROM [options].StrangleRuns WITH (HOLDLOCK) WHERE Status IN ('queued','running'))
        OR EXISTS (SELECT 1 FROM [options].IndexAnalysisRuns WITH (HOLDLOCK) WHERE Status = 'running')
        OR EXISTS (SELECT 1 FROM [options].OptionChainSnapshots WITH (HOLDLOCK) WHERE Status IN ('queued','running'))
        THROW 51005, 'Active options work must be drained or cancelled before cutover.', 1;

    DECLARE @Known TABLE (TenantId uniqueidentifier, OwnerId uniqueidentifier, BrokerUserId nvarchar(50),
                          PRIMARY KEY (TenantId, OwnerId));
    INSERT @Known
    SELECT parsed.TenantId, parsed.OwnerId, b.BrokerUserId
    FROM [options].BrokerConnections b WITH (HOLDLOCK)
    CROSS APPLY (VALUES (TRY_CONVERT(uniqueidentifier, LEFT(b.UserKey, 36)),
                         TRY_CONVERT(uniqueidentifier, RIGHT(b.UserKey, 36)))) parsed(TenantId, OwnerId)
    WHERE DATALENGTH(b.UserKey) = 146
      AND LOWER(b.UserKey) = LOWER(CONCAT(CONVERT(nvarchar(36), parsed.TenantId), N':', CONVERT(nvarchar(36), parsed.OwnerId)))
      AND parsed.TenantId <> '00000000-0000-0000-0000-000000000000'
      AND parsed.OwnerId <> '00000000-0000-0000-0000-000000000000'
      AND NULLIF(TRIM(b.BrokerUserId), N'') IS NOT NULL;
    DECLARE @Unbound bigint = (SELECT COUNT_BIG(*) FROM [options].BrokerConnections) - (SELECT COUNT_BIG(*) FROM @Known);
    SELECT (SELECT COUNT_BIG(*) FROM @Known) AS VerifiedOwnerMappings, @Unbound AS UnboundLogins,
           (SELECT COUNT_BIG(*) FROM [options].StockQuarterlyFundamentals WITH (HOLDLOCK)) AS LegacyQuarters,
           (SELECT COUNT_BIG(*) FROM dbo.IndianStockQuarterlyFundamentals WITH (HOLDLOCK)) AS DestinationQuarters;
    IF @Mode = 'PREVIEW'
    BEGIN
        ROLLBACK;
        RETURN;
    END;
    IF @Mode = 'PRESERVE'
    BEGIN
        INSERT dbo.IndianStockQuarterlyFundamentals
            (StockId, QuarterEnd, ReportingBasis, Revenue, OperatingProfit, NetProfit, Eps,
             ReportedAt, Source, SourceUrl, CapturedAt, UpdatedAt)
        SELECT StockId, QuarterEnd, ReportingBasis, Revenue, OperatingProfit, NetProfit, Eps,
               ReportedAt, Source, SourceUrl, CapturedAt, UpdatedAt
        FROM [options].StockQuarterlyFundamentals q
        WHERE NOT EXISTS (SELECT 1 FROM dbo.IndianStockQuarterlyFundamentals t WITH (UPDLOCK,HOLDLOCK)
                          WHERE t.StockId = q.StockId AND t.QuarterEnd = q.QuarterEnd AND t.ReportingBasis = q.ReportingBasis);

        INSERT dbo.BrokerAccounts
            (Id, TenantId, OwnerId, Market, Broker, Label, BrokerUserId, UsesTotp, Status, IsDataDefault, Version)
        SELECT NEWID(), k.TenantId, k.OwnerId, N'india', N'zerodha', N'Zerodha', k.BrokerUserId, 0, N'setup-required',
               CASE WHEN EXISTS (SELECT 1 FROM dbo.BrokerAccounts a WITH (UPDLOCK,HOLDLOCK)
                                 WHERE a.TenantId = k.TenantId AND a.OwnerId = k.OwnerId AND a.Market = N'india'
                                   AND (a.IsDataDefault = 1 OR (a.Broker = N'zerodha' AND a.BrokerUserId IS NOT NULL)))
                    THEN 0 ELSE 1 END, NEWID()
        FROM @Known k
        WHERE NOT EXISTS (SELECT 1 FROM dbo.BrokerAccounts a WITH (UPDLOCK,HOLDLOCK)
                          WHERE a.TenantId = k.TenantId AND a.OwnerId = k.OwnerId AND a.Market = N'india'
                            AND a.Broker = N'zerodha' AND a.BrokerUserId = k.BrokerUserId);
    END;

    IF EXISTS (
        SELECT StockId, QuarterEnd, CONVERT(varbinary(40),ReportingBasis), Revenue, OperatingProfit, NetProfit, Eps,
               ReportedAt, CONVERT(varbinary(80),Source), CONVERT(varbinary(1000),SourceUrl), CapturedAt, UpdatedAt
        FROM [options].StockQuarterlyFundamentals
        EXCEPT
        SELECT StockId, QuarterEnd, CONVERT(varbinary(40),ReportingBasis), Revenue, OperatingProfit, NetProfit, Eps,
               ReportedAt, CONVERT(varbinary(80),Source), CONVERT(varbinary(1000),SourceUrl), CapturedAt, UpdatedAt
        FROM dbo.IndianStockQuarterlyFundamentals WITH (HOLDLOCK))
        THROW 51006, 'Missing or conflicting quarterly history. No changes committed.', 1;
    IF EXISTS (SELECT TenantId, OwnerId, CONVERT(varbinary(200),BrokerUserId) FROM @Known
               EXCEPT SELECT TenantId, OwnerId, CONVERT(varbinary(200),BrokerUserId) FROM dbo.BrokerAccounts WITH (HOLDLOCK)
               WHERE Market = N'india' AND Broker = N'zerodha')
        THROW 51007, 'Missing or conflicting broker identity. Run PRESERVE and verify mappings.', 1;

    IF @Mode = 'CLEANUP'
    BEGIN
        IF @Unbound > 0 AND ISNULL(@DiscardUnboundLogins,0) <> 1
            THROW 51008, 'Unbound logins found. Resolve ownership or explicitly acknowledge discarding them.', 1;
        ALTER TABLE [options].StrangleRuns DROP CONSTRAINT FK_StrangleRuns_Strategy;
        DROP TABLE [options].StrangleStrategies, [options].StrangleRuns;
        DROP TABLE [options].StrategyOutcomes, [options].StrategyLegs, [options].StrategySuggestions;
        DROP TABLE [options].AiSelections, [options].ConstituentValuationSnapshots, [options].ForecastOutcomes;
        DROP TABLE [options].ForecastRuns, [options].InstrumentQuoteSnapshots, [options].MarketSnapshotBatches;
        DROP TABLE [options].IndexAnalysisRuns, [options].OptionChainSnapshots, [options].DerivativeInstruments;
        DROP TABLE [options].IndexConstituentHistory, [options].ExchangeSessions, [options].MarketIndices;
        DROP TABLE [options].IndexMembershipHistory, [options].IndexMembershipSources, [options].IndexPeHistory;
        DROP TABLE [options].IndexPeSources, [options].IndexPricingObservations, [options].IndexValuationObservations;
        DROP TABLE [options].StockQuarterlyFundamentals, [options].BrokerConnections;
        DELETE FROM dbo.JobRuns WHERE JobType IN ('options_analysis','options_strangle');
        IF EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = @Schema)
            THROW 51009, 'Unexpected remaining schema objects.', 1;
        DROP SCHEMA [options];
    END;
    COMMIT;
    SELECT @Mode AS CompletedMode, COUNT_BIG(*) AS PreservedOwnerMappings FROM @Known;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    THROW;
END CATCH;
