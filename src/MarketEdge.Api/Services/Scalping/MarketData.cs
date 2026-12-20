namespace MarketEdge.Api.Services.Scalping;

public sealed record MinuteBar(DateTimeOffset Start, decimal Open, decimal High, decimal Low, decimal Close)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long Volume { get; init; }
}
public sealed record OptionContract(string Provider, string Symbol, string InstrumentId, DateOnly Expiry,
    decimal Strike, string Right, int LotSize, decimal TickSize);
public sealed record OptionDepth(OptionContract Contract, decimal Bid, int BidUnits, decimal Ask, int AskUnits,
    DateTimeOffset ReceivedAt, DateTimeOffset? ExchangeAt);
public sealed record SpotTick(decimal Price, DateTimeOffset ReceivedAt, DateTimeOffset? ExchangeAt,
    OptionDepth[] Depth);
public sealed record MarketHistory(DateTimeOffset Open, DateTimeOffset Close, decimal[] PriorCloses,
    MinuteBar[] Minutes, string Source);

internal sealed record OptionMinute(OptionContract Contract, MinuteBar Bar);
internal sealed record OptionHistory(OptionContract Contract, IReadOnlyDictionary<DateTimeOffset, MinuteBar> Minutes);

internal interface IHistoricalOptionFeed
{
    Task<OptionHistory> ReadOptionAsync(PortfolioActor owner, Guid accountId, Guid version, DateOnly session,
        decimal entrySpot, string right, CancellationToken ct);
}

public interface IScalpFeed
{
    Task<MarketHistory> HistoryAsync(PortfolioActor owner, string market, Guid? accountId, DateOnly session,
        DateTimeOffset asOf, CancellationToken ct);
    IAsyncEnumerable<SpotTick> StreamAsync(PortfolioActor owner, Guid accountId, DateOnly session,
        Func<OptionContract?> held, CancellationToken ct);
}
