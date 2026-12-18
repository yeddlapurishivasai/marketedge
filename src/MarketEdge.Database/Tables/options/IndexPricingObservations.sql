CREATE TABLE [options].[IndexPricingObservations]
(
    -- INR91D = RBI 91-day cut-off YTM; index codes = official Div Yield.
    [Series] NVARCHAR(20) NOT NULL,
    [ObservationDate] DATE NOT NULL,
    [CapturedAt] DATETIME2 NOT NULL,
    [PercentValue] DECIMAL(9,6) NULL,
    [SourceUrl] NVARCHAR(500) NOT NULL,
    CONSTRAINT [PK_IndexPricingObservations] PRIMARY KEY ([Series], [ObservationDate], [CapturedAt]),
    CONSTRAINT [CK_IndexPricingObservations_Series] CHECK ([Series] IN (N'INR91D', N'NIFTY50', N'SENSEX')),
    CONSTRAINT [CK_IndexPricingObservations_Percent] CHECK
        (([PercentValue] IS NOT NULL AND [PercentValue] BETWEEN 0 AND 100)
          OR ([PercentValue] IS NULL AND [Series] <> N'INR91D')),
    CONSTRAINT [CK_IndexPricingObservations_Date] CHECK
        ([ObservationDate] <= CONVERT(DATE, DATEADD(MINUTE, 330, [CapturedAt])))
);
