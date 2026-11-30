CREATE TABLE [portfolio].[Commands] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [PositionId] UNIQUEIDENTIFIER NOT NULL,
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    CONSTRAINT [FK_PortfolioCommands_Position] FOREIGN KEY ([PortfolioId], [PositionId])
        REFERENCES [portfolio].[Positions]([PortfolioId], [Id]),
    CONSTRAINT [UQ_PortfolioCommands_Request] UNIQUE ([PortfolioId], [RequestId]),
    CONSTRAINT [CK_PortfolioCommands_Status] CHECK ([Status] IN (N'pending', N'cancelled', N'completed')),
    INDEX [IX_PortfolioCommands_Status] ([PortfolioId], [Status], [At])
);
GO
CREATE UNIQUE INDEX [UX_PortfolioCommands_Pending] ON [portfolio].[Commands] ([PortfolioId], [PositionId])
    WHERE [Status] = N'pending';
