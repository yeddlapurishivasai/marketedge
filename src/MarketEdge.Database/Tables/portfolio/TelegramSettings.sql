CREATE TABLE [portfolio].[TelegramOwnerBots] (
    [TenantId] UNIQUEIDENTIFIER NOT NULL, [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [IntegrationId] UNIQUEIDENTIFIER NOT NULL, [BotUserId] BIGINT NOT NULL,
    [BotVersion] INT NOT NULL, [Ciphertext] VARBINARY(256) NOT NULL,
    [LinkedSenderId] BIGINT NULL, [GroupId] BIGINT NULL,
    [ListenerId] UNIQUEIDENTIFIER NULL, [HeartbeatAt] DATETIMEOFFSET NULL,
    [NextOffset] BIGINT NOT NULL, [OffsetAdvancedAt] DATETIMEOFFSET NULL,
    CONSTRAINT [PK_TelegramOwnerBots] PRIMARY KEY ([TenantId], [OwnerId]),
    CONSTRAINT [UQ_TelegramOwnerBots_Integration] UNIQUE ([IntegrationId]),
    CONSTRAINT [UQ_TelegramOwnerBots_Bot] UNIQUE ([BotUserId]),
    CONSTRAINT [CK_TelegramOwnerBots_Values] CHECK ([BotVersion] > 0 AND [BotUserId] > 0
        AND [LinkedSenderId] > 0 AND [GroupId] < 0 AND [NextOffset] >= 0
        AND ([GroupId] IS NULL OR [LinkedSenderId] IS NOT NULL)
        AND ([ListenerId] IS NULL AND [HeartbeatAt] IS NULL OR [ListenerId] IS NOT NULL AND [HeartbeatAt] IS NOT NULL))
);
GO
CREATE UNIQUE NONCLUSTERED INDEX [UX_Portfolios_TelegramOwnerScope] ON [portfolio].[Portfolios] ([TenantId], [OwnerId], [Id]);
GO
CREATE TABLE [portfolio].[TelegramPortfolioTopics] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL, [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [RouteVersion] INT NOT NULL, [ChatId] BIGINT NULL, [MessageThreadId] INT NULL,
    [Enabled] BIT NOT NULL, [NotifyPlans] BIT NOT NULL, [NotifyTrades] BIT NOT NULL,
    CONSTRAINT [PK_TelegramPortfolioTopics] PRIMARY KEY ([PortfolioId]),
    CONSTRAINT [FK_TelegramPortfolioTopics_Portfolio] FOREIGN KEY ([TenantId],[OwnerId],[PortfolioId])
        REFERENCES [portfolio].[Portfolios] ([TenantId],[OwnerId],[Id]),
    CONSTRAINT [FK_TelegramPortfolioTopics_Bot] FOREIGN KEY ([TenantId],[OwnerId])
        REFERENCES [portfolio].[TelegramOwnerBots] ([TenantId],[OwnerId]),
    CONSTRAINT [CK_TelegramPortfolioTopics_Route] CHECK ([RouteVersion] > 0 AND
        ([ChatId] IS NULL AND [MessageThreadId] IS NULL AND [Enabled] = 0
        OR [ChatId] IS NOT NULL AND [ChatId] < 0 AND [MessageThreadId] IS NOT NULL AND [MessageThreadId] > 1))
);
GO
CREATE UNIQUE INDEX [UX_TelegramPortfolioTopics_Destination] ON [portfolio].[TelegramPortfolioTopics] ([ChatId],[MessageThreadId])
    WHERE [ChatId] IS NOT NULL AND [MessageThreadId] IS NOT NULL;
GO
CREATE TABLE [portfolio].[TelegramLinkChallenges] (
    [Digest] CHAR(64) NOT NULL, [TenantId] UNIQUEIDENTIFIER NOT NULL, [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL, [Kind] VARCHAR(8) NOT NULL,
    [BotVersion] INT NOT NULL, [RouteVersion] INT NOT NULL, [ExpiresAt] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [PK_TelegramLinkChallenges] PRIMARY KEY ([Digest]),
    CONSTRAINT [FK_TelegramLinkChallenges_Portfolio] FOREIGN KEY ([TenantId],[OwnerId],[PortfolioId])
        REFERENCES [portfolio].[Portfolios] ([TenantId],[OwnerId],[Id]),
    CONSTRAINT [FK_TelegramLinkChallenges_Bot] FOREIGN KEY ([TenantId],[OwnerId])
        REFERENCES [portfolio].[TelegramOwnerBots] ([TenantId],[OwnerId]),
    CONSTRAINT [CK_TelegramLinkChallenges_Kind] CHECK ([Kind]='topic' OR [Kind]='owner'),
    CONSTRAINT [UQ_TelegramLinkChallenges_Portfolio] UNIQUE ([PortfolioId],[Kind])
);
GO
