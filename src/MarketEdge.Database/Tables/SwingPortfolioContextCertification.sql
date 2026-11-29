CREATE TABLE [dbo].[SwingPortfolioContextCertification]
(
    [Market] NVARCHAR(10) NOT NULL,
    [SessionDate] DATE NOT NULL,
    [ExchangeCloseUtc] DATETIME2(0) NOT NULL,
    [BarsFinalizedUtc] DATETIME2(0) NOT NULL,
    [CutoffUtc] DATETIME2(0) NOT NULL,
    [Stage2RunId] INT NOT NULL,
    [TechnicalRunId] INT NOT NULL,
    [FundamentalRunId] INT NOT NULL,
    [SourceDigest] VARCHAR(64) NOT NULL,
    [ProofJson] NVARCHAR(MAX) NOT NULL,
    [ImportedAtUtc] DATETIME2(0) NOT NULL DEFAULT SYSUTCDATETIME(),
    CONSTRAINT [PK_SwingPortfolioContextCertification] PRIMARY KEY ([Market], [SessionDate]),
    CONSTRAINT [CK_SwingPortfolioContextCertification_Market] CHECK ([Market] IN ('india', 'us')),
    CONSTRAINT [CK_SwingPortfolioContextCertification_Cutoff] CHECK (
        [ExchangeCloseUtc] <= [BarsFinalizedUtc] AND [BarsFinalizedUtc] <= [CutoffUtc]),
    CONSTRAINT [CK_SwingPortfolioContextCertification_Proof] CHECK (ISJSON([ProofJson]) = 1)
);
