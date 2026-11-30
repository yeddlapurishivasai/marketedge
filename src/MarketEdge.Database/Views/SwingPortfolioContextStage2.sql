CREATE VIEW [dbo].[SwingPortfolioContextStage2]
AS
    SELECT 'india' AS Market, RunId, WeekNumber, Symbol, CompanyName, SectorName, Classification,
        IsStage2, WeeksInStage2, RSScore, RSRank, MomentumScore, Quadrant, ADClassification, ADRatio
    FROM dbo.IndianStageAnalysisResults
    UNION ALL
    SELECT 'us', RunId, WeekNumber, Symbol, CompanyName, SectorName, Classification,
        IsStage2, WeeksInStage2, RSScore, RSRank, MomentumScore, Quadrant, ADClassification, ADRatio
    FROM dbo.USStageAnalysisResults;
GO
