CREATE TABLE [dbo].[MarketEdgeUsers] (
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [ObjectId] UNIQUEIDENTIFIER NOT NULL,
    [DisplayName] NVARCHAR(256) NOT NULL,
    [Email] NVARCHAR(320) NOT NULL,
    [Role] VARCHAR(5) NOT NULL CHECK ([Role] IN ('Admin', 'User')),
    [Enabled] BIT NOT NULL,
    [Version] INT NOT NULL CHECK ([Version] > 0),
    CONSTRAINT [PK_MarketEdgeUsers] PRIMARY KEY ([TenantId], [ObjectId])
);
GO
CREATE TABLE [dbo].[MarketEdgeAccessChanges] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [ObjectId] UNIQUEIDENTIFIER NOT NULL,
    [ActorId] UNIQUEIDENTIFIER NOT NULL,
    [Role] VARCHAR(5) NOT NULL,
    [Enabled] BIT NOT NULL,
    [Version] INT NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    UNIQUE ([TenantId], [ObjectId], [Version])
);
