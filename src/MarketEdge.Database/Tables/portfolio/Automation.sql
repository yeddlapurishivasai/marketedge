CREATE TABLE [portfolio].[OpeningCandles] (
    [Market] NVARCHAR(8) NOT NULL,
    [Date] DATE NOT NULL,
    [Open] DATETIMEOFFSET NOT NULL,
    [Close] DATETIMEOFFSET NOT NULL,
    [Source] NVARCHAR(200) NOT NULL,
    [VerifiedAt] DATETIMEOFFSET NOT NULL,
    [CandleClose] DECIMAL(19,6) NULL,
    CONSTRAINT [PK_PortfolioOpeningCandles] PRIMARY KEY ([Market],[Date]),
    CONSTRAINT [CK_PortfolioOpeningCandles_Bounds] CHECK (([Market] = 'us' OR [Market] = 'india') AND [Open] < [Close]),
    CONSTRAINT [CK_PortfolioOpeningCandles_Price] CHECK ([CandleClose] > 0)
);
GO
CREATE TABLE [portfolio].[Models] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [Provider] VARCHAR(32) NOT NULL CONSTRAINT [CK_PortfolioModels_Provider] CHECK ([Provider] = 'azure_foundry'),
    [Name] NVARCHAR(120) NOT NULL,
    [Endpoint] NVARCHAR(512) NOT NULL,
    [Deployment] NVARCHAR(120) NOT NULL,
    [BaseModel] NVARCHAR(120) NULL,
    [ProtectedKey] NVARCHAR(MAX) NOT NULL,
    [InputRate] DECIMAL(18,6) NOT NULL CONSTRAINT [CK_PortfolioModels_InputRate] CHECK ([InputRate] > 0),
    [OutputRate] DECIMAL(18,6) NOT NULL CONSTRAINT [CK_PortfolioModels_OutputRate] CHECK ([OutputRate] > 0),
    [ContextTokens] INT NOT NULL,
    [OutputTokens] INT NOT NULL,
    [Enabled] BIT NOT NULL,
    [Version] INT NOT NULL,
    UNIQUE ([TenantId], [Id]),
    UNIQUE ([TenantId], [Name]),
    CONSTRAINT [CK_PortfolioModels_Limits] CHECK ([ContextTokens] > [OutputTokens] AND [OutputTokens] > 0)
);
GO
CREATE TABLE [portfolio].[SharedBots] (
    [TenantId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [ProtectedToken] NVARCHAR(MAX) NOT NULL,
    [Version] INT NOT NULL
);
GO
CREATE TABLE [portfolio].[Destinations] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_Destinations_Bot] REFERENCES [portfolio].[SharedBots]([TenantId]),
    [Name] NVARCHAR(120) NOT NULL,
    [ChatId] BIGINT NOT NULL CONSTRAINT [CK_Destinations_Chat] CHECK ([ChatId] < 0),
    [ThreadId] INT NOT NULL CONSTRAINT [CK_Destinations_Thread] CHECK ([ThreadId] > 1),
    [Enabled] BIT NOT NULL,
    [BotVersion] INT NOT NULL,
    [Version] INT NOT NULL,
    UNIQUE ([TenantId], [Id]),
    UNIQUE ([TenantId], [ChatId], [ThreadId])
);
GO
CREATE TABLE [portfolio].[Automation] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY CONSTRAINT [FK_Automation_Portfolio] REFERENCES [portfolio].[Portfolios]([Id]),
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [ModelId] UNIQUEIDENTIFIER NULL,
    [AccountId] UNIQUEIDENTIFIER NULL,
    [BudgetMicroUsd] INT NOT NULL CONSTRAINT [CK_Automation_Budget] CHECK ([BudgetMicroUsd] > 0),
    [AutoStart] BIT NOT NULL,
    [NightlyEnabled] BIT NOT NULL,
    [NightlyTime] TIME NOT NULL,
    [Session] DATE NULL,
    [StartedAt] DATETIMEOFFSET NULL,
    [Version] INT NOT NULL,
    CONSTRAINT [FK_Automation_Model] FOREIGN KEY ([TenantId],[ModelId]) REFERENCES [portfolio].[Models]([TenantId],[Id]),
    UNIQUE ([TenantId],[PortfolioId])
);
GO
CREATE TABLE [portfolio].[Subscriptions] (
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [DestinationId] UNIQUEIDENTIFIER NOT NULL,
    [BindingId] UNIQUEIDENTIFIER NOT NULL,
    PRIMARY KEY ([PortfolioId],[DestinationId]),
    CONSTRAINT [FK_Subscriptions_Automation] FOREIGN KEY ([TenantId],[PortfolioId]) REFERENCES [portfolio].[Automation]([TenantId],[PortfolioId]),
    CONSTRAINT [FK_Subscriptions_Destination] FOREIGN KEY ([TenantId],[DestinationId]) REFERENCES [portfolio].[Destinations]([TenantId],[Id])
);
GO
CREATE TABLE [portfolio].[WorkerJobs] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_WorkerJobs_Automation] REFERENCES [portfolio].[Automation]([PortfolioId]),
    [Session] DATE NOT NULL,
    [Kind] VARCHAR(12) NOT NULL,
    [CandleEnd] DATETIMEOFFSET NULL,
    [Status] VARCHAR(16) NOT NULL CONSTRAINT [CK_WorkerJobs_Status] CHECK (
        [Status]='queued' OR [Status]='running' OR [Status]='completed' OR [Status]='failed' OR [Status]='stopped'),
    [Version] INT NOT NULL,
    [LeaseId] UNIQUEIDENTIFIER NULL,
    [LeaseUntil] DATETIMEOFFSET NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [Detail] NVARCHAR(500) NULL,
    [ModelId] UNIQUEIDENTIFIER NULL,
    [ModelVersion] INT NULL,
    [BudgetMicroUsd] INT NULL,
    [InputRate] DECIMAL(18,6) NULL,
    [OutputRate] DECIMAL(18,6) NULL,
    [InputTokens] BIGINT NOT NULL,
    [OutputTokens] BIGINT NOT NULL,
    [ManualReviewThrough] DATE NULL,
    [Attempt] INT NOT NULL CONSTRAINT [DF_WorkerJobs_Attempt] DEFAULT (0),
    CONSTRAINT [CK_WorkerJobs_Attempt] CHECK ([Attempt]=0 OR ([Kind]='review' AND [Attempt]>0)),
    CONSTRAINT [CK_WorkerJobs_Kind] CHECK (([Kind]='review' AND [CandleEnd] IS NULL) OR ([Kind]='tick' AND [CandleEnd] IS NOT NULL)),
    CONSTRAINT [UQ_WorkerJobs_Attempt] UNIQUE ([PortfolioId],[Kind],[Session],[CandleEnd],[Attempt]),
    INDEX [IX_WorkerJobs_Recent] ([PortfolioId],[At] DESC)
);
GO
CREATE UNIQUE INDEX [UX_WorkerJobs_ActiveReview] ON [portfolio].[WorkerJobs] ([PortfolioId])
    WHERE [Kind]='review' AND [Status] IN ('queued','running');
GO
CREATE TABLE [portfolio].[WorkerHeartbeat] (
    [Id] INT NOT NULL PRIMARY KEY,
    [At] DATETIMEOFFSET NOT NULL
);
GO
CREATE TABLE [portfolio].[NotificationParts] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_NotificationParts_Automation] REFERENCES [portfolio].[Automation]([PortfolioId]),
    [EventId] UNIQUEIDENTIFIER NOT NULL,
    [DestinationId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_NotificationParts_Destination] REFERENCES [portfolio].[Destinations]([Id]),
    [BindingId] UNIQUEIDENTIFIER NOT NULL,
    [Part] INT NOT NULL,
    [ChatId] BIGINT NOT NULL,
    [ThreadId] INT NOT NULL,
    [BotVersion] INT NOT NULL,
    [DestinationVersion] INT NOT NULL,
    [Message] NVARCHAR(MAX) NOT NULL,
    [Status] VARCHAR(16) NOT NULL CONSTRAINT [CK_NotificationParts_Status] CHECK (
        [Status]='pending' OR [Status]='sending' OR [Status]='sent' OR [Status]='failed' OR [Status]='uncertain' OR [Status]='canceled'),
    [At] DATETIMEOFFSET NOT NULL,
    UNIQUE ([PortfolioId],[EventId],[DestinationId],[Part]),
    INDEX [IX_NotificationParts_Pending] ([Status],[At])
);
