CREATE TABLE [options].[IndexPeHistory]
(
    [IndexCode] NVARCHAR(20) NOT NULL,
    [TradeDate] DATE NOT NULL,
    [Pe] DECIMAL(18,6) NULL,
    [UnavailableReason] NVARCHAR(200) NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    [CapturedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_IndexPeHistory] PRIMARY KEY ([IndexCode], [TradeDate]),
    CONSTRAINT [CK_IndexPeHistory_Index] CHECK ([IndexCode] = N'NIFTY50' OR [IndexCode] = N'SENSEX'),
    CONSTRAINT [CK_IndexPeHistory_Value] CHECK
        (([Pe] IS NOT NULL AND [Pe] > 0 AND [UnavailableReason] IS NULL)
            OR ([Pe] IS NULL AND [UnavailableReason] IS NOT NULL))
);
