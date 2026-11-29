using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OpenSimulatedPositionRequest(Guid RequestId, string? Symbol, string? InstrumentType,
    string? Direction, int Quantity, int ContractMultiplier, decimal Price,
    [property: JsonConverter(typeof(ExplicitOffsetConverter))] DateTimeOffset ObservedAt, string? Source);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CloseSimulatedPositionRequest(Guid RequestId, [property: JsonRequired] decimal Price,
    [property: JsonConverter(typeof(ExplicitOffsetConverter))] DateTimeOffset ObservedAt, string? Source);

public sealed record SimulatedPositionResult(Guid PortfolioId, Guid PositionId, Guid RequestId,
    string Status, decimal CashDelta, decimal? RealizedPnl)
{
    public decimal CashDelta { get; init; } = ReceiptPrecision.SqlScale(CashDelta);
    public decimal? RealizedPnl { get; init; } = RealizedPnl is { } pnl ? ReceiptPrecision.SqlScale(pnl) : null;
}

internal static class ReceiptPrecision
{
    // Decimal preserves scale in JSON. Match the replay from DECIMAL(*,6) on the first response too.
    internal static decimal SqlScale(decimal amount) => decimal.Round(amount, 6) + 0.000000m;
}

public sealed record SimulatedMarkResult(Guid PortfolioId, Guid PositionId, Guid RequestId,
    string Status, decimal Price, DateTimeOffset ObservedAt);

public sealed record PortfolioPositionMark(Guid PortfolioId, Guid RequestId, Guid PositionId,
    string RequestHash, decimal Price, DateTimeOffset ObservedAt)
{
    public SimulatedMarkResult Receipt() => new(PortfolioId, PositionId, RequestId, "updated", ReceiptPrecision.SqlScale(Price), ObservedAt);
}

public sealed record AgentPositionList(Guid PortfolioId, string Currency, decimal Cash, List<PortfolioPosition> Positions);

public sealed class ExplicitOffsetConverter : JsonConverter<DateTimeOffset>
{
    internal static bool HasOffset(string text) => text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text
            && HasOffset(text)
            && reader.TryGetDateTimeOffset(out var value)) return value.ToUniversalTime();
        throw new JsonException("ObservedAt requires an ISO 8601 timestamp with an explicit UTC offset.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime());
}
