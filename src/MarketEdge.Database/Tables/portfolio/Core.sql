CREATE TABLE [portfolio].[Portfolios] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [Market] NVARCHAR(8) NOT NULL,
    [Currency] NVARCHAR(3) NOT NULL,
    [Strategy] NVARCHAR(32) NOT NULL,
    [MaxPositionAllocationPct] INT NOT NULL CONSTRAINT [DF_Portfolios_MaxPositionAllocationPct] DEFAULT (20),
    [Enabled] BIT NOT NULL CONSTRAINT [DF_Portfolios_Enabled] DEFAULT (0),
    [Archived] BIT NOT NULL,
    [Revision] INT NOT NULL,
    [ProfileVersion] INT NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [LastRunAt] DATETIMEOFFSET NULL,
    CONSTRAINT [CK_Portfolios_Market] CHECK (
        ([Market] = N'india' AND [Currency] = N'INR') OR ([Market] = N'us' AND [Currency] = N'USD')),
    CONSTRAINT [CK_Portfolios_Strategy] CHECK ([Strategy] IN
        (N'long_swing', N'long_intraday', N'short_intraday', N'index_derivatives_intraday', N'intraday_options_scalping')
        AND ([Enabled] = 0 OR ([Strategy] = N'long_swing' AND [Archived] = 0))),
    CONSTRAINT [CK_Portfolios_MaxPositionAllocationPct] CHECK ([MaxPositionAllocationPct] BETWEEN 5 AND 20),
    INDEX [IX_Portfolios_Owner] ([TenantId], [OwnerId], [CreatedAt])
);
GO
CREATE TABLE [portfolio].[Profiles] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [Version] INT NOT NULL,
    [Instructions] NVARCHAR(4000) NOT NULL,
    [ModelAlias] NVARCHAR(120) NOT NULL,
    [NightlyTime] TIME NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [PK_PortfolioProfiles] PRIMARY KEY ([PortfolioId], [Version])
);
GO
CREATE TABLE [portfolio].[ExchangeSessions] (
    [Market] NVARCHAR(8) NOT NULL,
    [Date] DATE NOT NULL,
    [Open] DATETIMEOFFSET NOT NULL,
    [Close] DATETIMEOFFSET NOT NULL,
    [Source] NVARCHAR(200) NOT NULL,
    [VerifiedAt] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [PK_PortfolioExchangeSessions] PRIMARY KEY ([Market], [Date]),
    CONSTRAINT [CK_PortfolioExchangeSessions_Bounds] CHECK ([Open] < [Close]),
    CONSTRAINT [CK_PortfolioExchangeSessions_Market] CHECK ([Market] IN (N'india', N'us'))
);
GO
CREATE TABLE [portfolio].[Plans] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [TargetSession] DATE NOT NULL,
    [AsOfSession] DATE NOT NULL,
    [SnapshotId] NVARCHAR(128) NOT NULL,
    [SourceDigest] NVARCHAR(128) NOT NULL,
    [ProfileVersion] INT NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [Active] BIT NOT NULL,
    CONSTRAINT [FK_PortfolioPlans_Profile] FOREIGN KEY ([PortfolioId], [ProfileVersion])
        REFERENCES [portfolio].[Profiles]([PortfolioId], [Version]),
    CONSTRAINT [UQ_PortfolioPlans_Scope] UNIQUE ([PortfolioId], [Id])
);
GO
CREATE UNIQUE INDEX [UX_PortfolioPlans_Active] ON [portfolio].[Plans] ([PortfolioId]) WHERE [Active] = 1;
GO
CREATE TABLE [portfolio].[PlanSelections] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [PlanId] UNIQUEIDENTIFIER NOT NULL,
    [Ticker] NVARCHAR(30) NOT NULL,
    [Rank] INT NOT NULL,
    [Confidence] DECIMAL(19,6) NOT NULL,
    [Reason] NVARCHAR(2000) NOT NULL,
    [StopEvidenceId] NVARCHAR(128) NOT NULL,
    [Stop] DECIMAL(19,6) NOT NULL,
    [Trigger] DECIMAL(19,6) NOT NULL,
    [MaxEntry] DECIMAL(19,6) NOT NULL,
    [MaxQuantity] INT NOT NULL,
    CONSTRAINT [PK_PortfolioPlanSelections] PRIMARY KEY ([PortfolioId], [PlanId], [Ticker]),
    CONSTRAINT [FK_PortfolioPlanSelections_Plan] FOREIGN KEY ([PortfolioId], [PlanId])
        REFERENCES [portfolio].[Plans]([PortfolioId], [Id])
);
GO
CREATE TABLE [portfolio].[Activity] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [ActorId] UNIQUEIDENTIFIER NOT NULL,
    [Kind] NVARCHAR(32) NOT NULL,
    [Detail] NVARCHAR(500) NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    INDEX [IX_PortfolioActivity_History] ([PortfolioId], [At])
);
GO
