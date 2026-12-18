CREATE TABLE [options].[IndexAnalysisRuns]
(
    [Id] BIGINT IDENTITY(1,1) NOT NULL,
    [UserKey] NVARCHAR(200) NOT NULL,
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [IndexCode] NVARCHAR(20) NOT NULL,
    [Slot] NVARCHAR(2) NOT NULL,
    [RequestedAt] DATETIME2 NOT NULL,
    [CompletedAt] DATETIME2 NULL,
    [Status] NVARCHAR(12) NOT NULL,
    [PredictionJson] NVARCHAR(MAX) NULL,
    CONSTRAINT [PK_IndexAnalysisRuns] PRIMARY KEY ([Id]),
    CONSTRAINT [UQ_IndexAnalysisRuns_Request] UNIQUE ([UserKey], [RequestId]),
    CONSTRAINT [CK_IndexAnalysisRuns_Index] CHECK ([IndexCode] IN (N'NIFTY50', N'SENSEX')),
    CONSTRAINT [CK_IndexAnalysisRuns_Slot] CHECK ([Slot] IN (N'W1', N'W2', N'M1', N'M2', N'M3')),
    CONSTRAINT [CK_IndexAnalysisRuns_Status] CHECK (
        ([Status] = N'completed' AND [CompletedAt] IS NOT NULL AND [PredictionJson] IS NOT NULL
            AND ISJSON([PredictionJson]) = 1)
        OR ([Status] IN (N'running', N'failed', N'pruned') AND [PredictionJson] IS NULL)),
    INDEX [IX_IndexAnalysisRuns_History] NONCLUSTERED
        ([UserKey], [IndexCode], [Slot], [Status], [CompletedAt] DESC, [Id] DESC)
);
