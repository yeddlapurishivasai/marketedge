namespace MarketEdge.Api.Models;

public sealed record AnalysisRequest(string IndexCode, string Slot, Guid RequestId, DateOnly? ExpectedExpiry = null);
public sealed record AnalysisSlot(string Id, int FundamentalPct, DateOnly? Expiry, DateTimeOffset? TargetAt,
    int? Sessions, string? Overlap, string? UnavailableReason);
public sealed record OptionGreeks(decimal Delta, decimal Gamma, decimal Theta, decimal Vega, decimal Rho);
public sealed record OptionMetric(decimal Premium, decimal? IvPct, OptionGreeks? Greeks);
public sealed record ExpiryMetrics(DateOnly Expiry, decimal? AtmStrike, OptionMetric? Call, OptionMetric? Put,
    decimal? Straddle, decimal? PremiumDifference, decimal? Forward, decimal? AtmIvPct,
    decimal? ImpliedMove, decimal? ImpliedMovePct, decimal? SkewIvPoints, decimal? WingPriceDifference,
    string? FutureSymbol, DateOnly? FutureExpiry, decimal? FuturePrice, decimal? BasisPoints,
    DateTimeOffset? ObservedAt, string PriceBasis, string? Limitation);
public sealed record MarketStatistics(decimal? Atr14, decimal? RealisedVolPct, decimal? GapPct,
    decimal? OpeningLow, decimal? OpeningHigh, decimal? IntradayChangePct,
    decimal? Return1Pct = null, decimal? Return5Pct = null, decimal? Return20Pct = null,
    int CompletedBars = 0, string? OpeningBreak = null, bool? GapFilled = null,
    decimal? RecentMovePct = null, bool? Reversal = null);
public sealed record AnalysisMarket(OptionLevelSummary Levels, DateTimeOffset Cutoff, DateTimeOffset? DayTarget,
    string DayLabel, IReadOnlyList<AnalysisSlot> Slots, IReadOnlyList<ExpiryMetrics> Derivatives,
    MarketStatistics Statistics, IReadOnlyList<string> Warnings);

public sealed record PriceBand(decimal Low, decimal High);
public sealed record RangeOutlook(string Role, string Label, DateTimeOffset TargetAt, PriceBand Travel,
    PriceBand Close, string Direction, int? Samples);
public sealed record ReferenceLeg(string Symbol, string Action, string Type, decimal Strike);
public sealed record FuturesExit(string Symbol, DateOnly Expiry, decimal Lower, decimal Upper,
    int CandleMinutes, DateTimeOffset ExitBy);
public sealed record ManualExitPlan(DateTimeOffset IntradayExitBy, DateTimeOffset? CarryExitBy,
    FuturesExit? Intraday, FuturesExit? Carry, bool PlanningOnly, string? Limitation);
public sealed record SpreadSide(string Side, SpreadEstimate? Pair, string? Reason);
public sealed record SpreadEstimate(string ShortSymbol, decimal Sell, string HedgeSymbol, decimal Buy,
    int LotSize, decimal NetCredit, decimal Reward, decimal StressedLoss, decimal RewardRisk, decimal MaxLoss,
    decimal EstimatedCosts, string Method);
public sealed record StopSide(decimal Level, string Basis, string Status, string Code, string? Reason,
    SpreadSide? Spread = null);
public sealed record TargetStops(string Role, string? Symbol, DateOnly? FutureExpiry, int CandleMinutes,
    DateTimeOffset ExitBy, DateTimeOffset? ValidUntil, StopSide Put, StopSide Call);
public sealed record SellingReference(IReadOnlyList<ReferenceLeg> Legs, int LotSize, decimal GrossCredit,
    decimal GrossMaxLoss, decimal? EstimatedCosts, decimal? NetCredit, decimal? NetMaxLoss,
    decimal LowerBreakeven, decimal UpperBreakeven, FuturesExit Intraday, FuturesExit? Carry,
    bool PlanningOnly, string Instructions);
public sealed record ReferenceAnalytics(IReadOnlyList<OptionMetric> Legs, OptionGreeks NetGreeks);
public sealed record PredictionOutput(string IndexCode, string Slot, DateOnly? Expiry, DateTimeOffset AsOf,
    DateTimeOffset GeneratedAt, int FundamentalPct, decimal EffectiveFundamentalPct,
    IReadOnlyList<RangeOutlook> Outlooks, SellingReference? Reference, string? ReferenceLimitation,
    IReadOnlyList<string> Reasons, IReadOnlyList<string> Limitations, string Source,
    string Model, string RulesVersion, string PromptVersion, long InputTokens, long OutputTokens,
    decimal? CostUsd, IReadOnlyList<RangeOutlook>? CalculatedOutlooks = null, ManualExitPlan? ManualExits = null,
    IReadOnlyList<TargetStops>? Stops = null, string? PricingSource = null, DateOnly? PricingAsOf = null);
public sealed record AnalysisResponse(AnalysisMarket? Market, PredictionOutput? Prediction,
    ReferenceAnalytics? Analytics, string? Error, bool Replayed = false, bool Disconnected = false);
