using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MarketEdge.Api.Models;

[Table("OptionChainSnapshots", Schema = "options")]
public sealed class OptionChainSnapshot
{
    public int Id { get; set; }
    [MaxLength(200)] public string UserKey { get; set; } = "";
    [MaxLength(50)] public string BrokerUserId { get; set; } = "";
    public DateTime LoginAt { get; set; }
    [MaxLength(20)] public string IndexCode { get; set; } = "";
    [MaxLength(10)] public string Trigger { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CapturedAt { get; set; }
    [ConcurrencyCheck, MaxLength(12)] public string Status { get; set; } = "queued";
    public string? PayloadJson { get; set; }
    [MaxLength(500)] public string? ErrorMessage { get; set; }
}

public sealed record OiPeak(decimal Strike, long OpenInterest);
public sealed record OptionExpiryLevels(DateOnly Expiry, bool Nearest, bool Monthly,
    decimal? Support, decimal? Resistance, OiPeak? HighestCallOi, OiPeak? HighestPutOi);
public sealed record ChartLevels(string Timeframe, decimal? Support, decimal? Resistance,
    DateTimeOffset? LastBarAt, int BarCount);

public sealed record MarketInputQuote(string Instrument, DateOnly? Expiry, DateTimeOffset ObservedAt,
    decimal LastPrice, decimal? PreviousClose, decimal? Open, decimal? High, decimal? Low, bool Delayed)
{
    public decimal? ChangePct => PreviousClose is > 0 ? (LastPrice / PreviousClose.Value - 1) * 100 : null;
}

public sealed record OptionLevelSummary(decimal Spot, DateTimeOffset SpotObservedAt, string Basis,
    IReadOnlyList<ChartLevels> Charts, IReadOnlyList<OptionExpiryLevels> Expiries, IReadOnlyList<string> Warnings,
    MarketInputQuote? IndiaVix, MarketInputQuote? CrudeOil, bool FromDailyClose = false);

public sealed record OptionChainResult(string IndexCode, string Status, OptionLevelSummary? Levels = null, AnalysisMarket? Market = null);
