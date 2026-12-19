CREATE TABLE [dbo].[IndianStockQuarterlyFundamentals]
(
    [StockId] INT NOT NULL,
    [QuarterEnd] DATE NOT NULL,
    [ReportingBasis] NVARCHAR(20) NOT NULL,
    [Revenue] DECIMAL(28,4) NULL,
    [OperatingProfit] DECIMAL(28,4) NULL,
    [NetProfit] DECIMAL(28,4) NULL,
    [Eps] DECIMAL(20,6) NULL,
    [ReportedAt] DATE NULL,
    [Source] NVARCHAR(40) NOT NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    [CapturedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_StockQuarterlyFundamentals] PRIMARY KEY ([StockId], [QuarterEnd], [ReportingBasis]),
    CONSTRAINT [FK_StockQuarterlyFundamentals_Stock] FOREIGN KEY ([StockId]) REFERENCES [dbo].[IndianStocks]([Id]),
    CONSTRAINT [CK_StockQuarterlyFundamentals_Basis] CHECK ([ReportingBasis] IN (N'consolidated', N'standalone')),
    CONSTRAINT [CK_StockQuarterlyFundamentals_Quarter] CHECK
        (MONTH([QuarterEnd]) IN (3,6,9,12) AND [QuarterEnd] = EOMONTH([QuarterEnd])),
    CONSTRAINT [CK_StockQuarterlyFundamentals_Result] CHECK
        ([Revenue] IS NOT NULL OR [OperatingProfit] IS NOT NULL OR [NetProfit] IS NOT NULL),
    INDEX [IX_StockQuarterlyFundamentals_Quarter] NONCLUSTERED ([QuarterEnd], [StockId])
);
