CREATE TABLE [portfolio].[Portfolios] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [OwnerId] UNIQUEIDENTIFIER NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [Market] NVARCHAR(8) NOT NULL,
    [Currency] NVARCHAR(3) NOT NULL,
    [Strategy] NVARCHAR(32) NOT NULL,
    [MaxPositionAllocationPct] INT NOT NULL CONSTRAINT [DF_Portfolios_MaxPositionAllocationPct] DEFAULT (20),
    [Enabled] BIT NOT NULL,
    [Archived] BIT NOT NULL,
    [Revision] INT NOT NULL,
    [ProfileVersion] INT NOT NULL,
    [CreatedAt] DATETIMEOFFSET NOT NULL,
    [LastRunAt] DATETIMEOFFSET NULL,
    CONSTRAINT [CK_Portfolios_Market] CHECK (
        ([Market] = N'india' AND [Currency] = N'INR') OR ([Market] = N'us' AND [Currency] = N'USD')),
    CONSTRAINT [CK_Portfolios_MaxPositionAllocationPct] CHECK (
        [MaxPositionAllocationPct] >= (5) AND [MaxPositionAllocationPct] <= (20)),
    INDEX [IX_Portfolios_Owner] ([TenantId], [OwnerId], [CreatedAt])
);
GO
