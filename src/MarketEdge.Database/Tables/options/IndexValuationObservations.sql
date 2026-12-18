CREATE TABLE [options].[IndexValuationObservations]
(
    [IndexCode] NVARCHAR(20) NOT NULL,
    [TradeDate] DATE NOT NULL,
    [CapturedAt] DATETIME2 NOT NULL,
    [Pe] DECIMAL(18,6) NULL,
    [UnavailableReason] NVARCHAR(200) NULL,
    [Close] DECIMAL(20,6) NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    CONSTRAINT [PK_IndexValuationObservations] PRIMARY KEY ([IndexCode], [TradeDate], [CapturedAt]),
    CONSTRAINT [CK_IndexValuationObservations_Index] CHECK ([IndexCode] = N'NIFTY50' OR [IndexCode] = N'SENSEX'),
    CONSTRAINT [CK_IndexValuationObservations_Pe] CHECK
        (([Pe] IS NOT NULL AND [Pe] > 0 AND [UnavailableReason] IS NULL)
            OR ([Pe] IS NULL AND [UnavailableReason] IS NOT NULL)),
    CONSTRAINT [CK_IndexValuationObservations_Close] CHECK ([Close] IS NULL OR [Close] > 0)
);
