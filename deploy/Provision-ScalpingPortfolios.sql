-- Development-managed data only. Bind @IndiaSwingId and @UsSwingId (uniqueidentifier)
-- and @Apply (bit). Preview with 0. Never copy credentials, automation or subscriptions.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Tenant uniqueidentifier, @Owner uniqueidentifier, @Capital decimal(28,6);
DECLARE @Now datetimeoffset = SYSUTCDATETIME();
DECLARE @Strategy nvarchar(32) = N'intraday_options_scalping';
DECLARE @New TABLE (Id uniqueidentifier PRIMARY KEY, Market nvarchar(8) UNIQUE);

BEGIN TRY
    BEGIN TRANSACTION;

    SELECT @Tenant = i.TenantId, @Owner = i.OwnerId
    FROM portfolio.Portfolios i WITH (UPDLOCK, HOLDLOCK)
    JOIN portfolio.Portfolios u WITH (UPDLOCK, HOLDLOCK)
        ON u.TenantId = i.TenantId AND u.OwnerId = i.OwnerId
    WHERE i.Id = @IndiaSwingId AND i.Market = N'india' AND i.Strategy = N'long_swing' AND i.Archived = 0
      AND u.Id = @UsSwingId AND u.Market = N'us' AND u.Strategy = N'long_swing' AND u.Archived = 0;

    IF @Owner IS NULL OR @Owner = '00000000-0000-0000-0000-000000000000'
        OR @Tenant = '00000000-0000-0000-0000-000000000000'
        THROW 51000, 'Expected active India and US Swing portfolios for the same signed-in owner.', 1;

    IF EXISTS (
        SELECT Market FROM portfolio.Portfolios WITH (UPDLOCK, HOLDLOCK)
        WHERE TenantId = @Tenant AND OwnerId = @Owner AND Strategy = @Strategy
        GROUP BY Market HAVING COUNT(*) > 1 OR MAX(CAST(Archived AS int)) = 1
    )
        THROW 51001, 'Resolve duplicate or archived scalping portfolios before provisioning.', 1;

    INSERT @New (Id, Market)
    SELECT NEWID(), p.Market
    FROM portfolio.Portfolios p
    WHERE p.Id IN (@IndiaSwingId, @UsSwingId)
      AND NOT EXISTS (
          SELECT 1 FROM portfolio.Portfolios s WITH (UPDLOCK, HOLDLOCK)
          WHERE s.TenantId = @Tenant AND s.OwnerId = @Owner AND s.Strategy = @Strategy AND s.Market = p.Market
      );

    IF EXISTS (SELECT 1 FROM @New WHERE Market = N'india')
    BEGIN
        SELECT @Capital = SUM(Amount) FROM portfolio.CashLedger WITH (HOLDLOCK)
        WHERE PortfolioId = @IndiaSwingId AND Kind IN (N'opening', N'opening_adjustment');
        IF @Capital IS NULL OR @Capital <= 0 OR @Capital > 1000000000000
            THROW 51002, 'Expected positive India Swing starting capital within the supported range.', 1;
    END;

    IF @Apply = 1
    BEGIN
        INSERT portfolio.Portfolios
            (Id, TenantId, OwnerId, Name, Market, Currency, Strategy, MaxPositionAllocationPct,
             Enabled, Archived, Revision, ProfileVersion, CreatedAt)
        SELECT Id, @Tenant, @Owner,
            CASE Market WHEN N'india' THEN N'NIFTY Intraday Options Scalping' ELSE N'QQQ Intraday Options Scalping' END,
            Market, CASE Market WHEN N'india' THEN N'INR' ELSE N'USD' END, @Strategy, 20, 0, 0, 1, 1, @Now
        FROM @New;

        INSERT portfolio.Profiles (PortfolioId, Version, Instructions, ModelAlias, NightlyTime, [At])
        SELECT Id, 1, N'', N'Unconfigured', '19:00', @Now FROM @New;

        INSERT portfolio.CashLedger (Id, PortfolioId, RequestId, Kind, Amount, [At])
        SELECT NEWID(), Id, NEWID(), N'opening', @Capital, @Now FROM @New WHERE Market = N'india';

        INSERT portfolio.Activity (Id, PortfolioId, ActorId, Kind, Detail, [At])
        SELECT NEWID(), Id, @Owner, N'created', N'Paper portfolio provisioned by deployment.', @Now FROM @New;
    END;

    COMMIT TRANSACTION;
    SELECT Market, CASE WHEN @Apply = 1 THEN N'created' ELSE N'would create' END AS Result FROM @New;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
