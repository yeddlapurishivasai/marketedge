CREATE TABLE [options].[IndexPeSources]
(
    [IndexCode] NVARCHAR(20) NOT NULL,
    [LastAttemptAt] DATETIME2 NOT NULL,
    [LastSuccessAt] DATETIME2 NULL,
    [LastError] NVARCHAR(2000) NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    CONSTRAINT [PK_IndexPeSources] PRIMARY KEY ([IndexCode]),
    CONSTRAINT [CK_IndexPeSources_Index] CHECK ([IndexCode] = N'NIFTY50' OR [IndexCode] = N'SENSEX')
);
