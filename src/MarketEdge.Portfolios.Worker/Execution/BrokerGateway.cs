using System.Net;
using System.Text.Json;

namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed class BrokerRejection() : InvalidOperationException("Broker rejected the protective order.");

internal sealed record BrokerPermission(BrokerRoute Route, bool ReadOrdersAndPositions, bool WriteOrders,
    bool RegisteredEgress, bool BrokerRequirementsMet, bool NfoCarryForward, bool OptionProtection);

internal interface IExecutionTransport
{
    Task<BrokerPermission?> VerifyAsync(BrokerRoute route, CancellationToken ct);
    Task<HttpResponseMessage> SendAsync(BrokerRoute route, HttpRequestMessage request, CancellationToken ct);
}

// Default for unconfigured hosts.
internal sealed class DisabledExecutionTransport : IExecutionTransport
{
    public Task<BrokerPermission?> VerifyAsync(BrokerRoute route, CancellationToken ct) =>
        Task.FromResult<BrokerPermission?>(null);

    public Task<HttpResponseMessage> SendAsync(BrokerRoute route, HttpRequestMessage request, CancellationToken ct) =>
        throw new InvalidOperationException("India order transport is disabled.");
}

internal sealed class BrokerGateway(IExecutionTransport transport, BrokerRoute route,
    Func<bool, CancellationToken, Task<bool>> current)
{
    internal BrokerRoute Route => route;
    internal bool SahiPremium => route.Broker == "sahi" && transport is ILiveStop;

    internal async Task<bool> PermittedAsync(bool write, bool entry, CancellationToken ct)
    {
        if (entry && route.Broker != "zerodha" && !SahiPremium) return false;
        var proof = await transport.VerifyAsync(route, ct);
        return proof is { ReadOrdersAndPositions: true } && proof.Route == route &&
            (!write || proof is { WriteOrders: true, RegisteredEgress: true, BrokerRequirementsMet: true,
                NfoCarryForward: true, OptionProtection: true }) &&
            await current(entry, ct);
    }

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, CancellationToken ct,
        HttpContent? content = null, HttpStatusCode expected = HttpStatusCode.OK, bool entry = false)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (route.Broker == "zerodha") request.Headers.Add("X-Kite-Version", "3");
        if (!await PermittedAsync(method != HttpMethod.Get, entry, ct))
            throw new InvalidOperationException("Execution access unavailable.");
        using var response = await transport.SendAsync(route, request, ct);
        if (response.StatusCode == HttpStatusCode.BadRequest && path.StartsWith("/gtt/triggers", StringComparison.Ordinal)
            && (method == HttpMethod.Post || method == HttpMethod.Put)) throw new BrokerRejection();
        if (SahiPremium && !entry && path == "/v1/orders" && method == HttpMethod.Post &&
            response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity) throw new BrokerRejection();
        if (response.StatusCode != expected) throw new InvalidDataException("Unconfirmed broker operation.");
        if (expected == HttpStatusCode.NoContent) return default;
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (method == HttpMethod.Get && !await current(false, ct))
            throw new InvalidOperationException("Execution access changed during readback.");
        var root = doc.RootElement;
        if (route.Broker == "sahi") return root.Clone();
        if (root.GetProperty("status").GetString() != "success") throw new InvalidDataException("Unconfirmed Kite operation.");
        return root.GetProperty("data").Clone();
    }
}

internal sealed record OrderSnapshot(string Status, bool Final, int Filled, ExecutionFill[] Fills);
internal sealed record TriggerSnapshot(string Status, string? ChildOrderId, decimal? ChildLimit);

internal abstract class IndiaBroker(BrokerGateway gateway)
{
    protected BrokerGateway Gateway { get; } = gateway;
    public abstract bool SupportsProtection { get; }
    public abstract Task<string[]> PlaceAsync(string symbol, ExecutionOrder order, CancellationToken ct);
    public abstract Task CancelAsync(string orderId, CancellationToken ct);
    public abstract Task<OrderSnapshot> InspectAsync(string symbol, ExecutionOrder order, CancellationToken ct);
    public abstract Task<int> NetAsync(string symbol, CancellationToken ct);

    // An unknown acknowledgement is never retried. Only a verified order
    // correlation can recover it; Sahi does not document a client tag.
    public virtual Task<string?> RecoverAsync(string symbol, ExecutionOrder order, CancellationToken ct) =>
        Task.FromResult<string?>(null);
    public virtual Task<long> ProtectAsync(string symbol, Protection protection, CancellationToken ct) =>
        throw new NotSupportedException("No verified cross-instrument protection.");
    public virtual Task<TriggerSnapshot> TriggerAsync(string symbol, Protection protection, CancellationToken ct) =>
        throw new NotSupportedException("No verified cross-instrument protection.");
    public virtual Task CancelTriggerAsync(long triggerId, CancellationToken ct) =>
        throw new NotSupportedException("No verified cross-instrument protection.");

    protected static string Id(string? value) =>
        value is { Length: > 0 and <= 100 } && value.All(char.IsAsciiDigit) ? value :
            throw new InvalidDataException("Missing or invalid broker order id.");

    protected static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Inconsistent broker evidence.");
    }

    protected static string Text(JsonElement row, string key) =>
        row.GetProperty(key).GetString() is { Length: > 0 and <= 100 } value ? value :
            throw new InvalidDataException("Incomplete broker evidence.");

    protected static int Units(JsonElement positions, string symbol, string exchange, string name, string product, string qty)
    {
        var rows = positions.EnumerateArray().Where(r => Text(r, exchange) == "NFO" && Text(r, name) == symbol).ToArray();
        if (rows.Length == 0) return 0;
        Require(rows.Length == 1 && Text(rows[0], "product") == product);
        return rows[0].GetProperty(qty).GetInt32();
    }
}
