CREATE TABLE [portfolio].[Grants] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [PrincipalId] UNIQUEIDENTIFIER NOT NULL,
    [CanPlan] BIT NOT NULL,
    [CanExecute] BIT NOT NULL,
    [CanReadPositions] BIT NOT NULL CONSTRAINT [DF_PortfolioGrants_ReadPositions] DEFAULT (0),
    [CanOpenPositions] BIT NOT NULL CONSTRAINT [DF_PortfolioGrants_OpenPositions] DEFAULT (0),
    [CanClosePositions] BIT NOT NULL CONSTRAINT [DF_PortfolioGrants_ClosePositions] DEFAULT (0),
    [CanUpdatePositions] BIT NOT NULL CONSTRAINT [DF_PortfolioGrants_UpdatePositions] DEFAULT (0),
    CONSTRAINT [PK_PortfolioGrants] PRIMARY KEY ([PortfolioId], [PrincipalId]),
    CONSTRAINT [CK_PortfolioGrants_Separated] CHECK ([CanPlan] = 0 OR [CanExecute] = 0)
);
GO
CREATE TABLE [portfolio].[Positions] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [WatchItemId] UNIQUEIDENTIFIER NULL REFERENCES [portfolio].[WatchlistItems]([Id]),
    [Ticker] NVARCHAR(80) NOT NULL,
    [Quantity] INT NOT NULL,
    [Entry] DECIMAL(19,6) NOT NULL,
    [InitialStop] DECIMAL(19,6) NOT NULL,
    [CurrentStop] DECIMAL(19,6) NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [OpenedAt] DATETIMEOFFSET NOT NULL,
    [ClosedAt] DATETIMEOFFSET NULL,
    [LastPrice] DECIMAL(19,6) NULL,
    [MarkAt] DATETIMEOFFSET NULL,
    [Source] NVARCHAR(24) NULL,
    [EntryCost] DECIMAL(19,6) NOT NULL,
    [RealizedPnl] DECIMAL(28,6) NULL,
    [Origin] NVARCHAR(8) NOT NULL CONSTRAINT [DF_PortfolioPositions_Origin] DEFAULT (N'swing'),
    [InstrumentType] NVARCHAR(8) NOT NULL CONSTRAINT [DF_PortfolioPositions_InstrumentType] DEFAULT (N'stock'),
    [Direction] NVARCHAR(5) NOT NULL CONSTRAINT [DF_PortfolioPositions_Direction] DEFAULT (N'long'),
    [ContractMultiplier] INT NOT NULL CONSTRAINT [DF_PortfolioPositions_ContractMultiplier] DEFAULT (1),
    CONSTRAINT [UQ_PortfolioPositions_Scope] UNIQUE ([PortfolioId], [Id]),
    CONSTRAINT [CK_PortfolioPositions_Values] CHECK ([Quantity] > 0 AND [Entry] > 0 AND [EntryCost] > 0
        AND (([Origin] = N'swing' AND [Entry] > [InitialStop] AND [InitialStop] > 0
              AND [CurrentStop] >= [InitialStop] AND [Direction] = N'long' AND [InstrumentType] = N'stock')
          OR ([Origin] = N'agent' AND [WatchItemId] IS NULL AND [InitialStop] = 0 AND [CurrentStop] = 0
              AND ([Direction] = N'short' OR [Direction] = N'long')
              AND ([InstrumentType] = N'future' OR [InstrumentType] = N'option' OR [InstrumentType] = N'stock')
              AND [Quantity] <= 1000000 AND [EntryCost] = [Entry] * [Quantity] * [ContractMultiplier]))
        AND [ContractMultiplier] >= 1 AND [ContractMultiplier] <= 1000000 AND ([InstrumentType] <> N'stock' OR [ContractMultiplier] = 1)),
    CONSTRAINT [CK_PortfolioPositions_Status] CHECK ([Status] = N'voided' OR [Status] = N'closed' OR [Status] = N'open')
);
GO
CREATE UNIQUE INDEX [UX_PortfolioPositions_Open] ON [portfolio].[Positions] ([PortfolioId], [Ticker])
    WHERE [Status] = N'open' AND [Origin] = N'swing';
GO
CREATE TABLE [portfolio].[CashLedger] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [Kind] NVARCHAR(20) NOT NULL,
    [Amount] DECIMAL(28,6) NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [Note] NVARCHAR(240) NULL,
    CONSTRAINT [UQ_PortfolioCashLedger_Request] UNIQUE ([PortfolioId], [RequestId]),
    CONSTRAINT [CK_PortfolioCashLedger_Amount] CHECK ([Amount] <> 0 OR [Kind] = N'simulated_close'),
    INDEX [IX_PortfolioCashLedger_History] ([PortfolioId], [At])
);
GO
CREATE TABLE [portfolio].[Fills] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [PositionId] UNIQUEIDENTIFIER NOT NULL,
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [Side] NVARCHAR(4) NOT NULL,
    [Quantity] INT NOT NULL,
    [Price] DECIMAL(19,6) NOT NULL,
    [Fee] DECIMAL(19,6) NOT NULL,
    [Source] NVARCHAR(24) NOT NULL,
    [ObservedAt] DATETIMEOFFSET NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [RequestHash] CHAR(64) NULL,
    CONSTRAINT [FK_PortfolioFills_Position] FOREIGN KEY ([PortfolioId], [PositionId])
        REFERENCES [portfolio].[Positions]([PortfolioId], [Id]),
    CONSTRAINT [UQ_PortfolioFills_Side] UNIQUE ([PortfolioId], [PositionId], [Side]),
    CONSTRAINT [CK_PortfolioFills_Values] CHECK (([Side] = N'sell' OR [Side] = N'buy')
        AND [Quantity] > 0 AND [Fee] >= 0 AND ([Price] > 0
            OR ([Price] = 0 AND [RequestHash] IS NOT NULL AND [Source] = N'simulated')))
);
GO
CREATE UNIQUE INDEX [UX_PortfolioFills_SimulatedRequest] ON [portfolio].[Fills] ([PortfolioId], [RequestId])
    WHERE [RequestHash] IS NOT NULL;
GO
CREATE TABLE [portfolio].[PositionMarks] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [PositionId] UNIQUEIDENTIFIER NOT NULL,
    [RequestHash] CHAR(64) NOT NULL,
    [Price] DECIMAL(19,6) NOT NULL,
    [ObservedAt] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [PK_PortfolioPositionMarks] PRIMARY KEY ([PortfolioId], [RequestId]),
    CONSTRAINT [FK_PortfolioPositionMarks_Position] FOREIGN KEY ([PortfolioId], [PositionId])
        REFERENCES [portfolio].[Positions]([PortfolioId], [Id]),
    CONSTRAINT [CK_PortfolioPositionMarks_Price] CHECK ([Price] >= 0)
);
