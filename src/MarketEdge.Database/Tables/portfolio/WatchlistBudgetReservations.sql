CREATE TABLE [portfolio].[WatchlistBudgetReservations] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [TargetSession] DATE NOT NULL,
    [SnapshotId] VARCHAR(128) NOT NULL,
    [ActorId] UNIQUEIDENTIFIER NOT NULL,
    [ReservedAt] DATETIMEOFFSET NOT NULL,
    [MaxMicroUsd] INT NOT NULL,
    CONSTRAINT [PK_WatchlistBudgetReservations] PRIMARY KEY ([PortfolioId], [TargetSession]),
    CONSTRAINT [FK_WatchlistBudgetReservations_Portfolio] FOREIGN KEY ([PortfolioId]) REFERENCES [portfolio].[Portfolios]([Id]),
    CONSTRAINT [CK_WatchlistBudgetReservations_Limit] CHECK ([MaxMicroUsd] = 150000)
);
GO
