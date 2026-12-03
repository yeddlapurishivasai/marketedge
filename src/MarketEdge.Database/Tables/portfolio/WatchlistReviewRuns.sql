CREATE TABLE [portfolio].[WatchlistReviewRuns] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_WatchlistReviewRuns] PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [PrincipalId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [TargetSession] DATE NOT NULL,
    [SnapshotId] VARCHAR(64) NOT NULL,
    [RequestHash] VARCHAR(64) NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [DecisionsJson] NVARCHAR(MAX) NOT NULL,
    [ResultJson] NVARCHAR(MAX) NOT NULL,
    CONSTRAINT [FK_WatchlistReviewRuns_Plan] FOREIGN KEY ([PortfolioId], [PlanId])
        REFERENCES [portfolio].[Plans]([PortfolioId], [Id]),
    CONSTRAINT [CK_WatchlistReviewRuns_Json] CHECK (ISJSON([DecisionsJson]) = 1 AND ISJSON([ResultJson]) = 1),
    INDEX [IX_WatchlistReviewRuns_History] ([PortfolioId], [At] DESC)
);
