CREATE TABLE [options].[IndexMembershipHistory]
(
    [IndexCode] NVARCHAR(20) NOT NULL,
    [SnapshotDate] DATE NOT NULL,
    [Isin] NVARCHAR(12) NOT NULL,
    [Symbol] NVARCHAR(100) NULL,
    [CompanyName] NVARCHAR(300) NOT NULL,
    [StockId] INT NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    [CapturedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_IndexMembershipHistory] PRIMARY KEY ([IndexCode], [SnapshotDate], [Isin]),
    CONSTRAINT [CK_IndexMembershipHistory_Index] CHECK ([IndexCode] IN (N'NIFTY50', N'SENSEX')),
    CONSTRAINT [FK_IndexMembershipHistory_Stock] FOREIGN KEY ([StockId]) REFERENCES [dbo].[IndianStocks]([Id]),
    INDEX [IX_IndexMembershipHistory_Stock] NONCLUSTERED ([StockId], [SnapshotDate])
);
