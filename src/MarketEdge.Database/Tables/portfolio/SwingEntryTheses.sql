CREATE TABLE [portfolio].[SwingEntryTheses] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [Ticker] NVARCHAR(30) NOT NULL,
    [WatchItemId] UNIQUEIDENTIFIER NOT NULL,
    [Setup] NVARCHAR(400) NOT NULL,
    [Confirmation] NVARCHAR(400) NOT NULL,
    [Invalidation] NVARCHAR(400) NOT NULL,
    [PriorityRationale] NVARCHAR(400) NOT NULL,
    [ReplacePositionId] UNIQUEIDENTIFIER NULL,
    [ReplacementReason] NVARCHAR(600) NULL,
    [FilledPositionId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_SwingEntryTheses] PRIMARY KEY ([PortfolioId], [PlanId], [Ticker]),
    CONSTRAINT [FK_SwingEntryTheses_Selection] FOREIGN KEY ([PortfolioId], [PlanId], [Ticker])
        REFERENCES [portfolio].[PlanSelections]([PortfolioId], [PlanId], [Ticker]),
    CONSTRAINT [FK_SwingEntryTheses_WatchItem] FOREIGN KEY ([WatchItemId]) REFERENCES [portfolio].[WatchlistItems]([Id]),
    CONSTRAINT [FK_SwingEntryTheses_Replacement] FOREIGN KEY ([PortfolioId], [ReplacePositionId])
        REFERENCES [portfolio].[Positions]([PortfolioId], [Id]),
    CONSTRAINT [FK_SwingEntryTheses_Fill] FOREIGN KEY ([PortfolioId], [FilledPositionId])
        REFERENCES [portfolio].[Positions]([PortfolioId], [Id]),
    CONSTRAINT [CK_SwingEntryTheses_Text] CHECK (LEN(TRIM([Setup])) > 0 AND LEN(TRIM([Confirmation])) > 0
        AND LEN(TRIM([Invalidation])) > 0 AND LEN(TRIM([PriorityRationale])) > 0),
    CONSTRAINT [CK_SwingEntryTheses_Replacement] CHECK (([ReplacePositionId] IS NULL AND [ReplacementReason] IS NULL)
        OR ([ReplacePositionId] IS NOT NULL AND [ReplacementReason] IS NOT NULL AND LEN(TRIM([ReplacementReason])) > 0))
);
GO
CREATE UNIQUE INDEX [UX_SwingEntryTheses_Fill] ON [portfolio].[SwingEntryTheses] ([PortfolioId], [FilledPositionId])
    WHERE [FilledPositionId] IS NOT NULL;
GO
