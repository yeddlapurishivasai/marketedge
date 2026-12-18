CREATE TABLE [options].[IndexMembershipSources]
(
    [IndexCode] NVARCHAR(20) NOT NULL,
    [LastAttemptAt] DATETIME2 NOT NULL,
    [LastSuccessAt] DATETIME2 NULL,
    [LastError] NVARCHAR(2000) NULL,
    CONSTRAINT [PK_IndexMembershipSources] PRIMARY KEY ([IndexCode]),
    CONSTRAINT [CK_IndexMembershipSources_Index] CHECK ([IndexCode] IN (N'NIFTY50', N'SENSEX'))
);
