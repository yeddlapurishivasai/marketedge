-- One-time, data-only reset for the configured India and US Swing paper portfolios.
-- Not part of DACPAC publish. Review/backup first; this defaults to a locked preview.
-- Preserves watchlist/plans and statuses, portfolio settings, schedule history,
-- the original opening-capital ledger row, and Telegram delivery audit rows.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

DECLARE @ExecuteReset BIT = 0; -- Change to 1 only for the approved production execution.

DECLARE @Targets TABLE
(
    Market NVARCHAR(8) NOT NULL PRIMARY KEY,
    PortfolioId UNIQUEIDENTIFIER NOT NULL UNIQUE
);
INSERT @Targets (Market, PortfolioId) VALUES
    (N'india', '0cc8d4e0-b32f-4008-a30c-49e0920f3e62'),
    (N'us', 'e415ea48-a5ab-4759-a004-95be7bfe63c8');

DECLARE @Books TABLE
(
    PortfolioId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    Market NVARCHAR(8) NOT NULL,
    Strategy NVARCHAR(32) NOT NULL,
    TenantId UNIQUEIDENTIFIER NOT NULL,
    OwnerId UNIQUEIDENTIFIER NOT NULL,
    Revision INT NOT NULL
);
DECLARE @OpeningCapital TABLE
(
    PortfolioId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    Amount DECIMAL(28,6) NOT NULL
);

BEGIN TRY
    BEGIN TRANSACTION;

    INSERT @Books (PortfolioId, Market, Strategy, TenantId, OwnerId, Revision)
    SELECT p.Id, p.Market, p.Strategy, p.TenantId, p.OwnerId, p.Revision
    FROM portfolio.Portfolios AS p WITH (UPDLOCK, HOLDLOCK)
    JOIN @Targets AS t ON t.PortfolioId = p.Id;

    IF (SELECT COUNT(*) FROM @Books) <> 2
        THROW 51000, 'Reset stopped: both configured portfolio IDs must exist.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM @Books AS b
        JOIN @Targets AS t ON t.PortfolioId = b.PortfolioId
        WHERE b.Market <> t.Market OR b.Strategy <> N'long_swing'
    )
        THROW 51000, 'Reset stopped: a configured ID is not the expected market Swing portfolio.', 1;

    IF (SELECT COUNT(DISTINCT TenantId) FROM @Books) <> 1
        OR (SELECT COUNT(DISTINCT OwnerId) FROM @Books) <> 1
        THROW 51000, 'Reset stopped: the configured portfolios do not share one tenant and owner.', 1;

    IF EXISTS (SELECT 1 FROM @Books WHERE Revision = 2147483647)
        THROW 51000, 'Reset stopped: a portfolio revision cannot be incremented.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM @Targets AS t
        WHERE
            (SELECT COUNT(*) FROM portfolio.CashLedger AS c
             WHERE c.PortfolioId = t.PortfolioId AND c.Kind = N'opening') <> 1
    )
        THROW 51000, 'Reset stopped: expected exactly one original opening-capital ledger row per portfolio.', 1;

    INSERT @OpeningCapital (PortfolioId, Amount)
    SELECT c.PortfolioId, c.Amount
    FROM portfolio.CashLedger AS c
    JOIN @Targets AS t ON t.PortfolioId = c.PortfolioId
    WHERE c.Kind = N'opening';

    IF EXISTS
    (
        SELECT 1
        FROM portfolio.TelegramOutbox AS o WITH (UPDLOCK, HOLDLOCK)
        JOIN @Targets AS t ON t.PortfolioId = o.PortfolioId
        WHERE o.Kind = 'swing' AND o.Status IN ('pending', 'claimed', 'sending')
    )
        THROW 51000, 'Reset stopped: a Swing Telegram delivery is pending or in flight; resolve it and rerun.', 1;

    SELECT
        t.Market,
        t.PortfolioId,
        opening.Amount AS OriginalOpeningCapital,
        (SELECT COUNT_BIG(*) FROM portfolio.Positions AS p WHERE p.PortfolioId = t.PortfolioId) AS PositionsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.Fills AS f WHERE f.PortfolioId = t.PortfolioId) AS FillsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.PositionMarks AS m WHERE m.PortfolioId = t.PortfolioId) AS PositionMarksToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.Ticks AS x WHERE x.PortfolioId = t.PortfolioId) AS CandleReceiptsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.Commands AS c WHERE c.PortfolioId = t.PortfolioId) AS PositionCommandsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.CashLedger AS c
         WHERE c.PortfolioId = t.PortfolioId AND c.Kind <> N'opening') AS CashLedgerRowsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.Activity AS a
         WHERE a.PortfolioId = t.PortfolioId AND a.Kind IN
            (N'paper_entry', N'rotation_entry', N'stop_raised', N'entries_blocked', N'entry_skipped',
             N'risk_off_exit_skipped', N'protection_skipped', N'position_voided', N'close_requested',
             N'close_cancelled', N'simulated_mark', N'user_close', N'risk_off_exit', N'stop_exit',
             N'rotation_exit')) AS TradeActivityRowsToDelete,
        (SELECT COUNT_BIG(*) FROM portfolio.SwingEntryTheses AS s
         WHERE s.PortfolioId = t.PortfolioId
           AND (s.FilledPositionId IS NOT NULL OR s.ReplacePositionId IS NOT NULL)) AS ThesisPositionLinksToClear,
        (SELECT COUNT_BIG(*) FROM portfolio.TelegramOutbox AS o
         WHERE o.PortfolioId = t.PortfolioId AND o.Kind = 'swing') AS SwingOutboxRowsPreserved,
        (SELECT COUNT_BIG(*) FROM portfolio.SwingScheduleJobs AS j
         WHERE j.PortfolioId = t.PortfolioId) AS ScheduleHistoryRowsPreserved
    FROM @Targets AS t
    JOIN @OpeningCapital AS opening ON opening.PortfolioId = t.PortfolioId
    ORDER BY t.Market;

    IF @ExecuteReset = 0
    BEGIN
        ROLLBACK TRANSACTION;
        PRINT 'Preview only. No data was changed. Review counts and obtain production approval before setting @ExecuteReset = 1.';
        RETURN;
    END;

    UPDATE s
    SET FilledPositionId = NULL,
        ReplacePositionId = NULL,
        ReplacementReason = NULL
    FROM portfolio.SwingEntryTheses AS s
    JOIN @Targets AS t ON t.PortfolioId = s.PortfolioId
    WHERE s.FilledPositionId IS NOT NULL OR s.ReplacePositionId IS NOT NULL;

    DELETE FROM portfolio.PositionMarks
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets);

    DELETE FROM portfolio.Fills
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets);

    DELETE FROM portfolio.Commands
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets);

    DELETE FROM portfolio.Ticks
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets);

    DELETE FROM portfolio.CashLedger
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets)
      AND Kind <> N'opening';

    DELETE FROM portfolio.Activity
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets)
      AND Kind IN
        (N'paper_entry', N'rotation_entry', N'stop_raised', N'entries_blocked', N'entry_skipped',
         N'risk_off_exit_skipped', N'protection_skipped', N'position_voided', N'close_requested',
         N'close_cancelled', N'simulated_mark', N'user_close', N'risk_off_exit', N'stop_exit',
         N'rotation_exit');

    DELETE FROM portfolio.Positions
    WHERE PortfolioId IN (SELECT PortfolioId FROM @Targets);

    UPDATE p
    SET LastRunAt = NULL,
        Revision = Revision + 1
    FROM portfolio.Portfolios AS p
    JOIN @Targets AS t ON t.PortfolioId = p.Id;

    SELECT
        t.Market,
        t.PortfolioId,
        opening.Amount AS CashAfterReset,
        (SELECT COUNT_BIG(*) FROM portfolio.Positions AS p WHERE p.PortfolioId = t.PortfolioId) AS RemainingPositions,
        (SELECT COUNT_BIG(*) FROM portfolio.Fills AS f WHERE f.PortfolioId = t.PortfolioId) AS RemainingFills,
        (SELECT COUNT_BIG(*) FROM portfolio.Ticks AS x WHERE x.PortfolioId = t.PortfolioId) AS RemainingCandleReceipts
    FROM @Targets AS t
    JOIN @OpeningCapital AS opening ON opening.PortfolioId = t.PortfolioId
    ORDER BY t.Market;

    COMMIT TRANSACTION;
    PRINT 'Swing paper state reset committed. Watchlist and plan rows/statuses, schedule history, settings, and Telegram outbox were preserved.';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
