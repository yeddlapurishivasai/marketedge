-- Independent of the paper/simulation ledgers. Neither a data login nor an
-- Automation row grants execution authority. Revocation preserves all evidence.
CREATE TABLE [portfolio].[ScalpAuthorizations] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [SessionDate] DATE NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NOT NULL REFERENCES [dbo].[BrokerAccounts]([Id]),
    [Broker] NVARCHAR(20) NOT NULL,
    [BrokerUserId] NVARCHAR(100) NOT NULL,
    [SessionVersion] UNIQUEIDENTIFIER NOT NULL,
    [Version] UNIQUEIDENTIFIER NOT NULL,
    [Lots] INT NOT NULL,
    [MaxEntries] INT NOT NULL,
    [MaxDebit] DECIMAL(19,4) NOT NULL,
    [MaxDailyLoss] DECIMAL(19,4) NOT NULL,
    [PolicyVersion] NVARCHAR(80) NOT NULL,
    [ApprovedAt] DATETIMEOFFSET NOT NULL,
    [ExpiresAt] DATETIMEOFFSET NOT NULL,
    [RevokedAt] DATETIMEOFFSET NULL,
    [SelectionVersion] UNIQUEIDENTIFIER NULL,
    [StopPercent] DECIMAL(19,4) NULL,
    [LimitOffset] DECIMAL(19,4) NULL,
    [TargetPercent] DECIMAL(19,4) NULL,
    CONSTRAINT [UQ_ScalpAuthorization_Day] UNIQUE ([TenantId], [OwnerId], [PortfolioId], [SessionDate], [AccountId]),
    CONSTRAINT [UQ_ScalpAuthorization_Position] UNIQUE ([Id], [Broker], [BrokerUserId]),
    CONSTRAINT [CK_ScalpAuthorization_Terms] CHECK ([Broker] IN (N'sahi', N'zerodha')
        AND LEN([BrokerUserId]) > 0 AND LEN([PolicyVersion]) > 0 AND [ExpiresAt] > [ApprovedAt]
        AND [Lots] > 0 AND [MaxEntries] > 0 AND [MaxDebit] > 0 AND [MaxDailyLoss] > 0)
);
GO
CREATE UNIQUE INDEX [UX_ScalpAuthorizations_UserDay] ON [portfolio].[ScalpAuthorizations]
    ([TenantId], [OwnerId], [PortfolioId], [SessionDate]) WHERE [SelectionVersion] IS NOT NULL;
GO
CREATE TABLE [portfolio].[ScalpSelections] (
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [AccountId] UNIQUEIDENTIFIER NOT NULL REFERENCES [dbo].[BrokerAccounts]([Id]),
    [Lots] INT NOT NULL CHECK ([Lots] > 0),
    [Version] UNIQUEIDENTIFIER NOT NULL,
    PRIMARY KEY ([TenantId], [OwnerId], [PortfolioId])
);
GO
CREATE TABLE [portfolio].[ScalpDecisions] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [RunId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpRuns]([Id]),
    [Sequence] INT NOT NULL,
    [SignalAt] DATETIMEOFFSET NOT NULL,
    [EntryAt] DATETIMEOFFSET NOT NULL,
    [Expiry] DATE NOT NULL,
    [Strike] DECIMAL(19,4) NOT NULL,
    [Right] NVARCHAR(2) NOT NULL,
    [LotSize] INT NOT NULL,
    [NiftyStop] DECIMAL(19,4) NOT NULL,
    UNIQUE ([RunId], [Sequence]),
    INDEX [IX_ScalpDecisions_Recent] ([EntryAt] DESC)
);
GO
CREATE TABLE [portfolio].[ScalpIntents] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [AuthorizationId] UNIQUEIDENTIFIER NOT NULL,
    [AuthorizationVersion] UNIQUEIDENTIFIER NOT NULL,
    [Broker] NVARCHAR(20) NOT NULL,
    [BrokerUserId] NVARCHAR(100) NOT NULL,
    [SignalId] UNIQUEIDENTIFIER NOT NULL,
    [SignalAt] DATETIMEOFFSET NOT NULL,
    [Symbol] NVARCHAR(100) NOT NULL,
    [InstrumentId] NVARCHAR(100) NOT NULL,
    [Expiry] DATE NOT NULL,
    [Strike] DECIMAL(19,4) NOT NULL,
    [Right] NVARCHAR(2) NOT NULL,
    [LotSize] INT NOT NULL,
    [TickSize] DECIMAL(19,4) NOT NULL,
    [Units] INT NOT NULL,
    [Active] BIT NOT NULL,
    [State] NVARCHAR(48) NOT NULL,
    [UpdatedAt] DATETIMEOFFSET NOT NULL,
    [Revision] INT NOT NULL,
    [GrossInr] DECIMAL(19,4) NULL,
    CONSTRAINT [FK_ScalpIntent_Authority] FOREIGN KEY ([AuthorizationId], [Broker], [BrokerUserId])
        REFERENCES [portfolio].[ScalpAuthorizations] ([Id], [Broker], [BrokerUserId]),
    CONSTRAINT [UQ_ScalpIntent_Signal] UNIQUE ([AuthorizationId], [SignalId]),
    CONSTRAINT [CK_ScalpIntent_Contract] CHECK ([Right] IN (N'CE', N'PE') AND [Strike] > 0
        AND [LotSize] > 0 AND [TickSize] > 0 AND [Units] > 0 AND [Units] % [LotSize] = 0),
    CONSTRAINT [CK_ScalpIntent_Released] CHECK ([Active] = 1 OR [State] IN (N'Blocked', N'Flat', N'Unfilled'))
);
GO
-- A second link, portfolio, owner or trading day cannot claim the same broker
-- position. This intentionally fences the whole physical account, not a symbol.
CREATE UNIQUE INDEX [UX_ScalpIntent_Exposure] ON [portfolio].[ScalpIntents] ([Broker], [BrokerUserId]) WHERE [Active] = 1;
GO
CREATE TABLE [portfolio].[ScalpOrders] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [IntentId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpIntents]([Id]),
    [Leg] NVARCHAR(12) NOT NULL,
    [BrokerOrderId] NVARCHAR(100) NULL,
    [Units] INT NOT NULL,
    [LimitPrice] DECIMAL(19,4) NOT NULL,
    [Filled] INT NOT NULL,
    [AveragePrice] DECIMAL(19,8) NULL,
    [Status] NVARCHAR(48) NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [CancelRequestedAt] DATETIMEOFFSET NULL,
    CONSTRAINT [UQ_ScalpOrder_Leg] UNIQUE ([IntentId], [Leg]),
    CONSTRAINT [CK_ScalpOrder_Leg] CHECK ([Leg] IN (N'Entry', N'Exit', N'Child') AND [Units] > 0
        AND [LimitPrice] > 0 AND [Filled] BETWEEN 0 AND [Units])
);
GO
CREATE TABLE [portfolio].[ScalpOrderFills] (
    [OrderId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpOrders]([Id]),
    [TradeId] NVARCHAR(100) NOT NULL,
    [Units] INT NOT NULL,
    [Price] DECIMAL(19,4) NOT NULL,
    [FilledAt] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [PK_ScalpOrderFills] PRIMARY KEY ([OrderId], [TradeId]),
    CONSTRAINT [CK_ScalpOrderFill_Units] CHECK ([Units] > 0 AND [Price] > 0)
);
GO
CREATE TABLE [portfolio].[ScalpProtection] (
    [IntentId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY REFERENCES [portfolio].[ScalpIntents]([Id]),
    [TriggerId] BIGINT NULL,
    [Units] INT NOT NULL,
    [LastPrice] DECIMAL(19,4) NOT NULL,
    [StopTrigger] DECIMAL(19,4) NOT NULL,
    [StopLimit] DECIMAL(19,4) NOT NULL,
    [TargetTrigger] DECIMAL(19,4) NULL,
    [TargetLimit] DECIMAL(19,4) NULL,
    [Status] NVARCHAR(48) NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [CancelRequestedAt] DATETIMEOFFSET NULL,
    CONSTRAINT [CK_ScalpProtection_Bounds] CHECK ([Units] > 0 AND [StopLimit] > 0
        AND [StopTrigger] > 0 AND [StopTrigger] < [LastPrice]
        AND (([TargetTrigger] IS NULL AND [TargetLimit] IS NULL) OR
        ([TargetLimit] IS NOT NULL AND [TargetTrigger] IS NOT NULL AND [TargetLimit] > 0 AND [LastPrice] < [TargetTrigger])))
);
GO
