CREATE VIEW [dbo].[SwingPortfolioContextStage2]
AS
    SELECT 'india' AS Market, RunId, WeekNumber, Symbol, CompanyName, SectorName, Classification,
        IsStage2, WeeksInStage2, RSScore, RSRank, MomentumScore FROM dbo.IndianStageAnalysisResults
    UNION ALL
    SELECT 'us', RunId, WeekNumber, Symbol, CompanyName, SectorName, Classification,
        IsStage2, WeeksInStage2, RSScore, RSRank, MomentumScore FROM dbo.USStageAnalysisResults;
GO

CREATE VIEW [dbo].[SwingPortfolioContextBars]
AS
    SELECT 'india' AS Market, Ticker, BarDate, [Open], High, Low, [Close], Volume FROM dbo.IndianBars1D
    UNION ALL
    SELECT 'us', Ticker, BarDate, [Open], High, Low, [Close], Volume FROM dbo.USBars1D;
GO

CREATE VIEW [dbo].[SwingPortfolioContextScans]
AS
    SELECT 'india' AS Market, Id, RunId, ScannerName, ScanDate, Symbol, ClosePrice, DayChangePct,
        Volume, RelVolume, RsRating, TriggerDetails, CreatedAt FROM dbo.IndianTechnicalScannerResults
    UNION ALL
    SELECT 'us', Id, RunId, ScannerName, ScanDate, Symbol, ClosePrice, DayChangePct,
        Volume, RelVolume, RsRating, TriggerDetails, CreatedAt FROM dbo.USTechnicalScannerResults;
GO

CREATE VIEW [dbo].[SwingPortfolioContextFundamentals]
AS
    SELECT 'india' AS Market, Ticker, EarningsDate, IsStale, CapturedAt, UpdatedAt, EpsBeatPct,
        OpmExpansionYoyPct, OperatingProfitExpansionYoyPct, LatestRatingDate, LatestRatingGrade,
        LatestRatingAction, TargetMeanPrice, FundamentalConfidence, TechnicalConfidence,
        OverallConfidence, ConfidenceRationaleJson FROM dbo.IndianFundamentalIdeas
    UNION ALL
    SELECT 'us', Ticker, EarningsDate, IsStale, CapturedAt, UpdatedAt, EpsBeatPct,
        OpmExpansionYoyPct, OperatingProfitExpansionYoyPct, LatestRatingDate, LatestRatingGrade,
        LatestRatingAction, TargetMeanPrice, FundamentalConfidence, TechnicalConfidence,
        OverallConfidence, ConfidenceRationaleJson FROM dbo.USFundamentalIdeas;
GO

CREATE VIEW [dbo].[SwingPortfolioContextNearPivots]
AS
    SELECT 'india' AS Market, Id, Ticker, TradeType, Direction, ScannerHitCount, LastClose,
        PivotPrice, DistancePct, RelVolume, VolumeConfirmed, ScanDate, UpdatedAt FROM dbo.IndianNearPivots
    UNION ALL
    SELECT 'us', Id, Ticker, TradeType, Direction, ScannerHitCount, LastClose,
        PivotPrice, DistancePct, RelVolume, VolumeConfirmed, ScanDate, UpdatedAt FROM dbo.USNearPivots;
GO

CREATE VIEW [dbo].[SwingPortfolioContextBreakouts]
AS
    SELECT 'india' AS Market, Id, Ticker, TradeType, Direction, EntryScanner,
        EntryAt, EntryPrice, ExitAt, ExitPrice, PnLPct, ConfidenceScore FROM dbo.IndianBreakouts
    UNION ALL
    SELECT 'us', Id, Ticker, TradeType, Direction, EntryScanner,
        EntryAt, EntryPrice, ExitAt, ExitPrice, PnLPct, ConfidenceScore FROM dbo.USBreakouts;
GO

CREATE VIEW [dbo].[SwingPortfolioContextScannerCatalog]
AS
    SELECT CAST('us' AS VARCHAR(10)) AS Market, ScannerName
    FROM (VALUES ('US_SETUP'), ('US_WEEKLY_SETUP'), ('US_CONTRACTION'), ('US_EXTREME_CONTRACTION'),
        ('US_BULL_SNORT'), ('US_HIGH_TIGHT_FLAG'), ('US_LOW_TIGHT_FLAG'), ('US_POCKET_PIVOT'),
        ('US_WEEKEND_SCAN'), ('US_HIGHEST_VOLUME'), ('SHOWING_STRENGTH_US'), ('US_DOUBLERS_1M'),
        ('US_DOUBLERS_3M'), ('US_DOUBLERS_6M')) v(ScannerName)
    UNION ALL
    SELECT 'india', ScannerName
    FROM (VALUES ('NSE_SETUP'), ('NSE_WEEKLY_SETUP'), ('NSE_CONTRACTION'), ('NSE_EXTREME_CONTRACTION'),
        ('NSE_BULL_SNORT'), ('NSE_HIGH_TIGHT_FLAG'), ('NSE_LOW_TIGHT_FLAG'), ('NSE_POCKET_PIVOT'),
        ('NSE_WEEKEND_SCAN'), ('NSE_HIGHEST_VOLUME'), ('SHOWING_STRENGTH_NSE'), ('NSE_DOUBLERS_1M'),
        ('NSE_DOUBLERS_3M'), ('NSE_DOUBLERS_6M')) v(ScannerName);
