CREATE TABLE [portfolio].[Ticks] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL REFERENCES [portfolio].[Portfolios]([Id]),
    [RequestId] UNIQUEIDENTIFIER NOT NULL,
    [Session] DATE NOT NULL,
    [Slot] NVARCHAR(12) NOT NULL,
    [At] DATETIMEOFFSET NOT NULL,
    [WindowStart] DATETIMEOFFSET NULL,
    [ResultJson] NVARCHAR(MAX) NULL,
    CONSTRAINT [CK_PortfolioTicks_Result] CHECK ([ResultJson] IS NULL OR ISJSON([ResultJson]) = 1),
    CONSTRAINT [PK_PortfolioTicks] PRIMARY KEY ([PortfolioId], [RequestId])
);
GO
CREATE UNIQUE INDEX [UX_PortfolioTicks_Scheduled] ON [portfolio].[Ticks] ([PortfolioId], [Session], [Slot])
    WHERE [Slot] IN (N'morning', N'afternoon');
GO
CREATE UNIQUE INDEX [UX_PortfolioTicks_Window] ON [portfolio].[Ticks] ([PortfolioId], [Session], [WindowStart])
    WHERE [WindowStart] IS NOT NULL;
