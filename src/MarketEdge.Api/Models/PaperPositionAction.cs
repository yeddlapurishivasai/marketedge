using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

[JsonConverter(typeof(PaperPositionActionConverter))]
public abstract record PaperPositionAction
{
    public sealed record List : PaperPositionAction;
    public sealed record Entry(OpenSimulatedPositionRequest Request) : PaperPositionAction;
    public sealed record Update(Guid PositionId, CloseSimulatedPositionRequest Observation) : PaperPositionAction;
    public sealed record Close(Guid PositionId, CloseSimulatedPositionRequest Observation) : PaperPositionAction;
}

public sealed class PaperPositionActionConverter : JsonConverter<PaperPositionAction>
{
    public override PaperPositionAction Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var body = doc.RootElement;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("action", out var tag) || tag.ValueKind != JsonValueKind.String)
            throw new JsonException("A paper position action is required.");
        var action = tag.GetString();
        string[] fields = action switch
        {
            "list" => ["action"],
            "entry" => ["action", "requestId", "price", "observedAt", "source", "symbol", "instrumentType", "direction", "quantity", "contractMultiplier"],
            "update" or "close" => ["action", "requestId", "price", "observedAt", "source", "positionId"],
            _ => throw new JsonException("Action must be list, entry, update or close.")
        };
        var missing = fields.ToHashSet(StringComparer.Ordinal);
        foreach (var member in body.EnumerateObject())
            if (!missing.Remove(member.Name)) throw new JsonException("Unexpected or duplicate field for this action.");
        if (missing.Count > 0) throw new JsonException("Missing required position action field.");
        if (action == "list") return new PaperPositionAction.List();

        JsonElement Field(string key) => body.GetProperty(key);
        Guid Id(string key) => Field(key) is { ValueKind: JsonValueKind.String } elem && elem.TryGetGuid(out var id) && id != Guid.Empty
            ? id : throw new JsonException($"A non-empty {key} UUID is required.");
        string Text(string key) => Field(key) is { ValueKind: JsonValueKind.String } elem
            ? elem.GetString()! : throw new JsonException($"{key} must be a string.");
        int Count(string key) => Field(key) is { ValueKind: JsonValueKind.Number } elem && elem.TryGetInt32(out var value)
            ? value : throw new JsonException($"{key} must be an integer.");
        var observed = Field("observedAt");
        if (!ExplicitOffsetConverter.HasOffset(Text("observedAt")) || !observed.TryGetDateTimeOffset(out var at))
            throw new JsonException("ObservedAt requires an ISO 8601 timestamp with an explicit UTC offset.");
        if (Field("price") is not { ValueKind: JsonValueKind.Number } priceField || !priceField.TryGetDecimal(out var price))
            throw new JsonException("Price must be a decimal number.");
        var observation = new CloseSimulatedPositionRequest(Id("requestId"), price, at.ToUniversalTime(), Text("source"));
        return action switch
        {
            "entry" => new PaperPositionAction.Entry(new(observation.RequestId, Text("symbol"), Text("instrumentType"),
                Text("direction"), Count("quantity"), Count("contractMultiplier"), price, observation.ObservedAt, observation.Source)),
            "update" => new PaperPositionAction.Update(Id("positionId"), observation),
            _ => new PaperPositionAction.Close(Id("positionId"), observation)
        };
    }

    public override void Write(Utf8JsonWriter writer, PaperPositionAction value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Position actions are request-only.");
}
