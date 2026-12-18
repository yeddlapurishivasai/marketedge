CREATE TABLE [options].[OptionChainSnapshots]
(
    [Id] INT IDENTITY(1,1) NOT NULL,
    [UserKey] NVARCHAR(200) NOT NULL,
    [BrokerUserId] NVARCHAR(50) NOT NULL,
    [LoginAt] DATETIME2 NOT NULL,
    [IndexCode] NVARCHAR(20) NOT NULL,
    [Trigger] NVARCHAR(10) NOT NULL,
    [RequestedAt] DATETIME2 NOT NULL,
    [StartedAt] DATETIME2 NULL,
    [CapturedAt] DATETIME2 NULL,
    [Status] NVARCHAR(12) NOT NULL,
    [PayloadJson] NVARCHAR(MAX) NULL,
    [ErrorMessage] NVARCHAR(500) NULL,
    CONSTRAINT [PK_OptionChainSnapshots] PRIMARY KEY ([Id]),
    CONSTRAINT [CK_OptionChainSnapshots_Index] CHECK ([IndexCode] IN (N'NIFTY50', N'SENSEX')),
    CONSTRAINT [CK_OptionChainSnapshots_Trigger] CHECK ([Trigger] IN (N'nightly', N'manual')),
    CONSTRAINT [CK_OptionChainSnapshots_State] CHECK (
        ([Status] = N'completed' AND [CapturedAt] IS NOT NULL AND [PayloadJson] IS NOT NULL
            AND ISJSON([PayloadJson]) = 1 AND [ErrorMessage] IS NULL)
        OR ([Status] IN (N'queued', N'running', N'failed') AND [CapturedAt] IS NULL AND [PayloadJson] IS NULL)),
    INDEX [IX_OptionChainSnapshots_Latest] NONCLUSTERED ([UserKey], [BrokerUserId], [IndexCode], [Id] DESC),
    INDEX [IX_OptionChainSnapshots_Work] NONCLUSTERED ([Status], [Id]) INCLUDE ([RequestedAt])
);
