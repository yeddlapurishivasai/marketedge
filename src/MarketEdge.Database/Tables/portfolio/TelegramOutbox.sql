CREATE TABLE [portfolio].[TelegramOutbox] (
    [Id] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [PK_TelegramOutbox] PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_TelegramOutbox_Portfolio] REFERENCES [portfolio].[Portfolios]([Id]),
    [IntegrationId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_TelegramOutbox_Bot] REFERENCES [portfolio].[TelegramOwnerBots]([IntegrationId]),
    [ReceiptId] UNIQUEIDENTIFIER NOT NULL,
    [Kind] VARCHAR(24) NOT NULL,
    [BotVersion] INT NOT NULL,
    [BindingVersion] INT NOT NULL,
    [ChatId] BIGINT NOT NULL,
    [ThreadId] INT NOT NULL,
    [Message] NVARCHAR(1600) NOT NULL,
    [Status] VARCHAR(16) NOT NULL,
    [Attempts] INT NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [AvailableAt] DATETIMEOFFSET NOT NULL,
    [LeaseId] UNIQUEIDENTIFIER NULL,
    [LeaseUntil] DATETIMEOFFSET NULL,
    [SentAt] DATETIMEOFFSET NULL,
    CONSTRAINT [UQ_TelegramOutbox_Receipt] UNIQUE ([PortfolioId], [Kind], [ReceiptId]),
    CONSTRAINT [CK_TelegramOutbox_Kind] CHECK ([Kind]='test' OR [Kind]='swing' OR [Kind]='addition' OR [Kind]='plan'),
    CONSTRAINT [CK_TelegramOutbox_Status] CHECK ([Status]='canceled' OR [Status]='uncertain' OR [Status]='failed' OR [Status]='sent'
        OR [Status]='sending' OR [Status]='claimed' OR [Status]='pending'),
    CONSTRAINT [CK_TelegramOutbox_Destination] CHECK ([BotVersion] > 0 AND [BindingVersion] > 0 AND [ChatId] < 0 AND [ThreadId] > 1),
    CONSTRAINT [CK_TelegramOutbox_Lease] CHECK (([Status]='sending' OR [Status]='claimed') AND [LeaseId] IS NOT NULL AND [LeaseUntil] IS NOT NULL
        OR NOT ([Status]='sending' OR [Status]='claimed') AND [LeaseUntil] IS NULL),
    CONSTRAINT [CK_TelegramOutbox_Sent] CHECK ([Status] = 'sent' AND [SentAt] IS NOT NULL
        OR [Status] <> 'sent' AND [SentAt] IS NULL),
    CONSTRAINT [CK_TelegramOutbox_Message] CHECK ([Attempts] >= 0 AND LEN([Message]) > 0),
    INDEX [IX_TelegramOutbox_Claim] ([IntegrationId], [Status], [AvailableAt], [LeaseUntil]),
    INDEX [IX_TelegramOutbox_Summary] ([PortfolioId], [Status]) INCLUDE ([LeaseUntil], [SentAt])
);
GO
