CREATE TABLE [portfolio].[ScalpSettings] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY REFERENCES [portfolio].[Automation]([PortfolioId]),
    [Lots] INT NOT NULL CONSTRAINT [CK_ScalpSettings_Lots] CHECK ([Lots] > 0),
    [ModelVersion] INT NOT NULL,
    [Heartbeat] DATETIMEOFFSET NULL,
    [Problem] NVARCHAR(500) NULL,
    [StopRequestedAt] DATETIMEOFFSET NULL
);
GO
CREATE TABLE [portfolio].[ScalpRuns] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [Sequence] BIGINT IDENTITY(1,1) NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpSettings]([PortfolioId]),
    [Session] DATE NOT NULL,
    [Simulation] BIT NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [Status] VARCHAR(16) NOT NULL CONSTRAINT [CK_ScalpRuns_Status] CHECK (
        [Status]='queued' OR [Status]='running' OR [Status]='paused' OR [Status]='locked' OR
        [Status]='completed' OR [Status]='failed' OR [Status]='attention' OR
        [Status]='stopping' OR [Status]='stopped'),
    [Active] BIT NOT NULL,
    [LeaseId] UNIQUEIDENTIFIER NULL,
    [LeaseUntil] DATETIMEOFFSET NULL,
    [ModelId] UNIQUEIDENTIFIER NOT NULL,
    [ModelVersion] INT NOT NULL,
    [ModelName] NVARCHAR(120) NOT NULL,
    [Deployment] NVARCHAR(120) NOT NULL,
    [InputRate] DECIMAL(18,6) NOT NULL,
    [OutputRate] DECIMAL(18,6) NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NULL,
    [AccountVersion] UNIQUEIDENTIFIER NULL,
    [Lots] INT NOT NULL,
    [SettingsVersion] INT NOT NULL,
    [Budget] INT NOT NULL,
    [DailyBudget] INT NOT NULL,
    [Spent] INT NOT NULL,
    [Source] NVARCHAR(200) NOT NULL,
    [Error] NVARCHAR(500) NULL,
    [Bindings] NVARCHAR(MAX) NOT NULL,
    [State] NVARCHAR(MAX) NOT NULL,
    [OpenTrade] BIT NOT NULL,
    [Unsettled] INT NOT NULL,
    [Points] DECIMAL(19,6) NOT NULL,
    [Realized] DECIMAL(28,6) NULL,
    [LastObservation] DATETIMEOFFSET NULL,
    [Version] INT NOT NULL,
    CONSTRAINT [CK_ScalpRuns_Bounds] CHECK ([Spent]>=0 AND [Spent]<=[Budget] AND [DailyBudget]>0
        AND [Lots]>0 AND ISJSON([State])=1 AND ISJSON([Bindings])=1),
    INDEX [IX_ScalpRuns_History] ([PortfolioId],[Simulation],[Sequence] DESC)
);
GO
CREATE UNIQUE INDEX [UX_ScalpRuns_Day] ON [portfolio].[ScalpRuns] ([PortfolioId],[Session]) WHERE [Simulation]=0;
GO
CREATE UNIQUE INDEX [UX_ScalpRuns_Active] ON [portfolio].[ScalpRuns] ([PortfolioId],[Simulation]) WHERE [Active]=1;
GO
CREATE TABLE [portfolio].[ScalpRequests] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpSettings]([PortfolioId]),
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [Digest] CHAR(64) NOT NULL,
    [RunId] UNIQUEIDENTIFIER NOT NULL,
    PRIMARY KEY ([PortfolioId],[RequestId])
);
GO
CREATE TABLE [portfolio].[ScalpTape] (
    [RunId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpRuns]([Id]),
    [Sequence] INT NOT NULL,
    [Payload] VARBINARY(MAX) NOT NULL,
    PRIMARY KEY ([RunId],[Sequence])
);
GO
CREATE TABLE [portfolio].[ScalpReviews] (
    [RunId] UNIQUEIDENTIFIER NOT NULL,
    [SignalAt] DATETIMEOFFSET NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[ScalpSettings]([PortfolioId]),
    [Digest] CHAR(64) NOT NULL,
    [ModelId] UNIQUEIDENTIFIER NOT NULL,
    [ModelVersion] INT NOT NULL,
    [Reserved] INT NOT NULL,
    [Charged] INT NOT NULL,
    [InputTokens] BIGINT NOT NULL,
    [OutputTokens] BIGINT NOT NULL,
    [ElapsedMs] INT NOT NULL,
    [Answer] NVARCHAR(2048) NULL,
    [Failure] NVARCHAR(240) NULL,
    PRIMARY KEY ([RunId],[SignalAt]),
    INDEX [IX_ScalpReviews_Reuse] ([PortfolioId],[SignalAt],[Digest],[ModelId],[ModelVersion])
);
GO
CREATE TABLE [portfolio].[ScalpMessages] (
    [EventId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [RunId] UNIQUEIDENTIFIER NOT NULL,
    [Sequence] INT NOT NULL,
    [Simulation] BIT NOT NULL,
    UNIQUE ([RunId],[Sequence])
);
