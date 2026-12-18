using MarketEdge.Api.Models;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.Services;

// Request-local only. Never serialize broker books or candles into prediction history.
internal sealed record DerivativeBook(string Symbol, DateOnly Expiry, string Kind, decimal Strike,
    int LotSize, decimal TickSize, decimal? Bid, decimal? Ask, long? BidSize, long? AskSize,
    decimal? Last, long? Volume, long? OpenInterest, DateTimeOffset ObservedAt, DateTimeOffset? LastTradeAt);
internal sealed record ExitContract(string Symbol, DateOnly Expiry, decimal TickSize);
internal sealed record AnalysisInputs(string IndexCode, OptionLevelSummary Levels, DateTimeOffset Cutoff,
    DateTimeOffset? DayTarget, string DayLabel, IReadOnlyList<AnalysisSlot> Slots,
    IReadOnlyList<DerivativeBook> Books, IReadOnlyList<Bar> Daily, IReadOnlyList<Bar> Intraday,
    IReadOnlyList<Bar> Future5, IReadOnlyList<Bar> Future15, string? StopFuture,
    IReadOnlyDictionary<DateOnly, OptionsExchangeSession> Sessions, DateTime LoginAt,
    int ConnectionId = 0, string? BrokerId = null, DateTime? ConnectionUpdatedAt = null,
    ExitContract? ClosingFuture = null, string? FutureIssue = null, string? CoverageIssue = null);
internal sealed record PricedOption(DerivativeBook Book, OptionMetric Metric);
internal sealed record PricedExpiry(ExpiryMetrics Metrics, IReadOnlyList<PricedOption> Options);
