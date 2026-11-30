CREATE TABLE [portfolio].[SwingSchedules] (
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY CONSTRAINT [FK_SwingSchedules_Portfolio] REFERENCES [portfolio].[Portfolios]([Id]),
    [Enabled] BIT NOT NULL,
    [PostCloseDelayMinutes] INT NOT NULL CONSTRAINT [CK_SwingSchedules_Delay] CHECK ([PostCloseDelayMinutes] >= 1 AND [PostCloseDelayMinutes] <= 240),
    [Version] INT NOT NULL CONSTRAINT [CK_SwingSchedules_Version] CHECK ([Version] > 0),
    [ChangedAt] DATETIMEOFFSET NOT NULL
);
GO
CREATE TABLE [portfolio].[SwingScheduleJobs] (
    [Id] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [PortfolioId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [FK_SwingScheduleJobs_Schedule] REFERENCES [portfolio].[SwingSchedules]([PortfolioId]),
    [Session] DATE NOT NULL,
    [Slot] NVARCHAR(12) NOT NULL CONSTRAINT [CK_SwingScheduleJobs_Slot] CHECK ([Slot]='watchlist' OR [Slot]='afternoon' OR [Slot]='morning'),
    [Version] INT NOT NULL,
    [PrincipalId] UNIQUEIDENTIFIER NOT NULL,
    [DueAt] DATETIMEOFFSET NOT NULL,
    [ExpiresAt] DATETIMEOFFSET NOT NULL,
    [StartedAt] DATETIMEOFFSET NOT NULL,
    [FinishedAt] DATETIMEOFFSET NULL,
    [Status] NVARCHAR(16) NOT NULL CONSTRAINT [CK_SwingScheduleJobs_Status] CHECK ([Status]='failed' OR [Status]='succeeded' OR [Status]='running'),
    [ErrorCode] NVARCHAR(64) NULL,
    CONSTRAINT [UX_SwingScheduleJobs_Once] UNIQUE ([PortfolioId], [Session], [Slot]),
    INDEX [IX_SwingScheduleJobs_Latest] ([PortfolioId], [DueAt] DESC)
);
