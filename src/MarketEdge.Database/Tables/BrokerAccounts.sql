CREATE TABLE [dbo].[BrokerAccounts]
(
    [Id] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [Market] NVARCHAR(10) NOT NULL,
    [Broker] NVARCHAR(20) NOT NULL,
    [Label] NVARCHAR(80) NOT NULL,
    [BrokerUserId] NVARCHAR(100) NULL,
    [UsesTotp] BIT NOT NULL,
    [ProtectedCredentials] NVARCHAR(MAX) NULL,
    [ProtectedToken] NVARCHAR(MAX) NULL,
    [LoginAt] DATETIMEOFFSET NULL,
    [ExpiresAt] DATETIMEOFFSET NULL,
    [Status] NVARCHAR(24) NOT NULL,
    [IsDataDefault] BIT NOT NULL,
    [Version] UNIQUEIDENTIFIER NOT NULL,
    CONSTRAINT [PK_BrokerAccounts] PRIMARY KEY ([Id]),
    CONSTRAINT [CK_BrokerAccounts_Provider] CHECK ([Market] = N'india' AND
        (([Broker] = N'zerodha' AND [UsesTotp] = 0) OR [Broker] = N'sahi')),
    CONSTRAINT [CK_BrokerAccounts_Status] CHECK (
        ([Status] = N'connected' AND [ProtectedToken] IS NOT NULL AND [ProtectedCredentials] IS NOT NULL
            AND [BrokerUserId] IS NOT NULL AND [LoginAt] IS NOT NULL AND [ExpiresAt] IS NOT NULL AND [ExpiresAt] > [LoginAt])
        OR ([Status] IN (N'disconnected', N'relogin-required', N'setup-required') AND [ProtectedToken] IS NULL)),
    CONSTRAINT [CK_BrokerAccounts_Default] CHECK ([IsDataDefault] = 0 OR [BrokerUserId] IS NOT NULL)
);
GO
CREATE UNIQUE INDEX [UX_BrokerAccounts_Identity] ON [dbo].[BrokerAccounts]
    ([TenantId], [OwnerId], [Market], [Broker], [BrokerUserId]) WHERE [BrokerUserId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_BrokerAccounts_Default] ON [dbo].[BrokerAccounts]
    ([TenantId], [OwnerId], [Market]) WHERE [IsDataDefault] = 1;
