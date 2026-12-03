CREATE TABLE [portfolio].[WatchlistItems] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [Ticker] NVARCHAR(30) NOT NULL,
    [Rank] INT NOT NULL,
    [Confidence] DECIMAL(19,6) NOT NULL,
    [Reason] NVARCHAR(2000) NOT NULL,
    [FirstSession] DATE NOT NULL,
    [LastSession] DATE NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [Trigger] DECIMAL(19,6) NOT NULL,
    [MaxEntry] DECIMAL(19,6) NOT NULL,
    [Stop] DECIMAL(19,6) NOT NULL,
    [MaxQuantity] INT NOT NULL,
    [SetupKey] NVARCHAR(128) NOT NULL,
    [ReviewState] VARCHAR(24) NOT NULL CONSTRAINT [DF_WatchlistItems_ReviewState] DEFAULT ('unreviewed'),
    [ReviewPriority] INT NULL,
    [ReviewedForSession] DATE NULL,
    [ReviewedAt] DATETIMEOFFSET NULL,
    [ReviewReason] NVARCHAR(400) NULL,
    CONSTRAINT [CK_WatchlistItems_Review] CHECK (
        ([ReviewState] = 'review_unavailable' OR [ReviewState] = 'retire' OR [ReviewState] = 'suspend'
            OR [ReviewState] = 'wait_for_retest' OR [ReviewState] = 'keep' OR [ReviewState] = 'unreviewed')
        AND ([ReviewPriority] IS NULL OR [ReviewPriority] > 0)
        AND ([ReviewState] = 'unreviewed' OR
            ([ReviewedForSession] IS NOT NULL AND [ReviewedAt] IS NOT NULL AND LEN([ReviewReason]) > 0))),
    CONSTRAINT [FK_WatchlistItems_Plan] FOREIGN KEY ([PortfolioId], [PlanId])
        REFERENCES [portfolio].[Plans]([PortfolioId], [Id]),
    CONSTRAINT [CK_WatchlistItems_Values] CHECK ([Rank] > 0 AND ([Confidence] >= 0 AND [Confidence] <= 100)
        AND [Stop] > 0 AND [Trigger] > [Stop] AND [MaxEntry] >= [Trigger]
        AND [MaxQuantity] > 0 AND [LastSession] >= [FirstSession]),
    CONSTRAINT [CK_WatchlistItems_Status] CHECK ([Status] = N'converted' OR [Status] = N'invalidated'
        OR [Status] = N'expired' OR [Status] = N'removed' OR [Status] = N'omitted' OR [Status] = N'active'),
    INDEX [IX_WatchlistItems_Portfolio] ([PortfolioId], [Ticker], [FirstSession])
);
GO
CREATE UNIQUE INDEX [UX_PortfolioWatchlist_Active] ON [portfolio].[WatchlistItems] ([PortfolioId], [Ticker])
    WHERE [Status] = N'active';
GO
