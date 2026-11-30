CREATE TABLE [portfolio].[WatchlistProposals] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [PlannerId] UNIQUEIDENTIFIER NOT NULL,
    [SnapshotId] CHAR(64) NOT NULL,
    [RequestHash] CHAR(64) NOT NULL,
    [MaterialKey] CHAR(64) NOT NULL,
    [BaseRevision] INT NOT NULL,
    [IsIntraday] BIT NOT NULL,
    [TargetSession] DATE NOT NULL,
    [LastAllowedSession] DATE NOT NULL,
    [ValidUntil] DATETIMEOFFSET NOT NULL,
    [SavedAt] DATETIMEOFFSET NOT NULL,
    [PicksJson] NVARCHAR(MAX) NOT NULL,
    CONSTRAINT [UQ_WatchlistProposals_Permit] UNIQUE ([PortfolioId], [SnapshotId]),
    CONSTRAINT [UQ_WatchlistProposals_Scope] UNIQUE ([PortfolioId], [PlanId], [Id]),
    CONSTRAINT [FK_WatchlistProposals_Plan] FOREIGN KEY ([PortfolioId], [PlanId]) REFERENCES [portfolio].[Plans]([PortfolioId], [Id]),
    CONSTRAINT [CK_WatchlistProposals_Values] CHECK (ISJSON([PicksJson]) = 1 AND [SavedAt] < [ValidUntil]
        AND [TargetSession] <= [LastAllowedSession] AND [BaseRevision] > 0)
);
GO
CREATE TABLE [portfolio].[WatchlistPromotions] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [ProposalId] UNIQUEIDENTIFIER NOT NULL,
    [SubsetHash] CHAR(64) NOT NULL,
    [Revision] INT NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [ReceiptJson] NVARCHAR(MAX) NOT NULL,
    CONSTRAINT [UQ_WatchlistPromotions_Subset] UNIQUE ([ProposalId], [SubsetHash]),
    CONSTRAINT [UQ_WatchlistPromotions_Revision] UNIQUE ([PortfolioId], [Revision]),
    CONSTRAINT [UQ_WatchlistPromotions_Scope] UNIQUE ([PortfolioId], [PlanId], [Id]),
    CONSTRAINT [FK_WatchlistPromotions_Proposal] FOREIGN KEY ([PortfolioId], [PlanId], [ProposalId])
        REFERENCES [portfolio].[WatchlistProposals]([PortfolioId], [PlanId], [Id]),
    CONSTRAINT [CK_WatchlistPromotions_Receipt] CHECK (ISJSON([ReceiptJson]) = 1 AND [Revision] > 0)
);
GO
CREATE TABLE [portfolio].[WatchlistPromotionItems] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [Ticker] NVARCHAR(30) NOT NULL,
    [PromotionId] UNIQUEIDENTIFIER NOT NULL,
    CONSTRAINT [PK_WatchlistPromotionItems] PRIMARY KEY ([PortfolioId], [PlanId], [Ticker]),
    CONSTRAINT [FK_WatchlistPromotionItems_Promotion] FOREIGN KEY ([PortfolioId], [PlanId], [PromotionId])
        REFERENCES [portfolio].[WatchlistPromotions]([PortfolioId], [PlanId], [Id]),
    CONSTRAINT [FK_WatchlistPromotionItems_Selection] FOREIGN KEY ([PortfolioId], [PlanId], [Ticker])
        REFERENCES [portfolio].[PlanSelections]([PortfolioId], [PlanId], [Ticker])
);
GO
