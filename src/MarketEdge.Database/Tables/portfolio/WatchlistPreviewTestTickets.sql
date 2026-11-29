-- Each row explicitly funds one manual test preview up to USD 0.20. No default seed or automatic issuance.
CREATE TABLE [portfolio].[WatchlistPreviewTestTickets] (
    [Id] UNIQUEIDENTIFIER NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [TargetSession] DATE NOT NULL,
    [AcceptedPlanId] UNIQUEIDENTIFIER NOT NULL,
    [Slot] INT NOT NULL,
    [IssuedAt] DATETIMEOFFSET NOT NULL,
    [IssuedBy] UNIQUEIDENTIFIER NOT NULL,
    [ConsumedAt] DATETIMEOFFSET NULL,
    [ConsumedBy] UNIQUEIDENTIFIER NULL,
    [SnapshotId] VARCHAR(64) NULL,
    CONSTRAINT [PK_WatchlistPreviewTestTickets] PRIMARY KEY ([Id]),
    CONSTRAINT [UQ_WatchlistPreviewTestTickets_Slot] UNIQUE ([PortfolioId], [TargetSession], [Slot]),
    CONSTRAINT [FK_WatchlistPreviewTestTickets_Plan] FOREIGN KEY ([PortfolioId], [AcceptedPlanId])
        REFERENCES [portfolio].[Plans] ([PortfolioId], [Id]),
    CONSTRAINT [CK_WatchlistPreviewTestTickets_Slot] CHECK ([Slot] = 2 OR [Slot] = 1),
    CONSTRAINT [CK_WatchlistPreviewTestTickets_Issued] CHECK (
        [Id] <> '00000000-0000-0000-0000-000000000000' AND [IssuedBy] <> '00000000-0000-0000-0000-000000000000'),
    CONSTRAINT [CK_WatchlistPreviewTestTickets_Consumption] CHECK (
        [ConsumedAt] IS NULL AND [ConsumedBy] IS NULL AND [SnapshotId] IS NULL
        OR [ConsumedAt] IS NOT NULL AND [ConsumedAt] >= [IssuedAt]
            AND [ConsumedBy] IS NOT NULL AND [ConsumedBy] <> '00000000-0000-0000-0000-000000000000'
            AND [SnapshotId] IS NOT NULL AND LEN([SnapshotId]) = 64
            AND NOT ([SnapshotId]) COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%')
);
GO
