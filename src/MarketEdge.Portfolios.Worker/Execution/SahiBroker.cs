using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MarketEdge.Portfolios.Worker.Execution;

// https://docs.sahi.com/api/v1/reference/orders/ and /portfolio/
internal sealed class SahiBroker(BrokerGateway gateway) : IndiaBroker(gateway)
{
    public override bool SupportsProtection => Gateway.SahiPremium;

    internal readonly record struct Levels(decimal Trigger, decimal Limit, decimal Target);
    internal sealed record OrderEvidence(OrderSnapshot Snapshot, string Type, int Units, decimal Price, decimal Trigger, bool Placed);

    internal static bool Prices(Authorization a, decimal average, decimal tick, out Levels prices)
    {
        prices = default;
        if (a.Broker != "sahi" || a.TargetPercent is not > 0 || tick % .01m != 0 ||
            !LiveAccount.StopPrices(a, average, tick, out var trigger, out var limit)) return false;
        var target = decimal.Ceiling(average * (1 + a.TargetPercent.Value / 100m) / tick) * tick;
        if (target <= average || target > int.MaxValue / 100m) return false;
        prices = new(trigger, limit, target);
        return true;
    }

    private static int Paise(decimal price)
    {
        Require(price > 0 && price * 100 == decimal.Truncate(price * 100));
        return checked((int)(price * 100));
    }

    internal async Task<SahiPremium> QuoteAsync(string instrumentId, TimeProvider clock, CancellationToken ct) =>
        SahiPremium.Read(await Gateway.SendAsync(HttpMethod.Get, $"/v1/marketdata/quotes?i={Id(instrumentId)}", ct),
            instrumentId, clock.GetUtcNow());

    internal async Task<bool> OnlySellAsync(string symbol, ExecutionOrder sell, Levels prices, CancellationToken ct)
    {
        var book = await Gateway.SendAsync(HttpMethod.Get, "/v1/orders", ct);
        var working = book.GetProperty("orders").EnumerateArray().Where(o =>
            Text(o, "symbol") == symbol && Text(o, "exchange_segment") == "NFO" &&
            Text(o, "status") is not ("Completed" or "Cancelled" or "Rejected" or "PartialFilled")).ToArray();
        return working.Length == 1 && Text(working[0], "order_id") == sell.BrokerOrderId &&
            Text(working[0], "product") == "M" && working[0].GetProperty("qty").GetInt32() == sell.Units &&
            working[0].GetProperty("trigger_price").GetInt64() == Paise(prices.Trigger) &&
            working[0].GetProperty("price").GetInt64() == Paise(prices.Limit) &&
            Text(working[0], "txn_type") == "S" && Text(working[0], "order_type") == "SL-LMT" &&
            Text(working[0], "status") == "Open" && working[0].GetProperty("filled_qty").GetInt32() == 0;
    }

    internal async Task<string> PlaceStopAsync(string symbol, int units, Levels levels, CancellationToken ct)
    {
        var body = JsonContent.Create(new
        {
            exchange_segment = "NFO", symbol, txn_type = "S", qty = units, product = "M", validity = "DAY",
            order_type = "SL-LMT", trigger_price = Paise(levels.Trigger), price = Paise(levels.Limit)
        });
        var result = await Gateway.SendAsync(HttpMethod.Post, "/v1/orders", ct, body, HttpStatusCode.Created);
        return Id(result.GetProperty("order_ids").EnumerateArray().Single().GetString());
    }

    // Modify the original sell in place. A second standing sell could open a short position.
    internal async Task ModifySellAsync(string orderId, int totalUnits, Levels levels, bool target, CancellationToken ct)
    {
        var body = JsonContent.Create(new
        {
            qty = totalUnits, order_type = target ? "LMT" : "SL-LMT",
            price = Paise(target ? levels.Target : levels.Limit), trigger_price = target ? 0 : Paise(levels.Trigger)
        });
        var result = await Gateway.SendAsync(HttpMethod.Put, $"/v1/orders/{Id(orderId)}", ct, body);
        Require(Text(result, "order_id") == orderId);
    }

    public override async Task<string[]> PlaceAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var body = JsonContent.Create(new
        {
            exchange_segment = "NFO", symbol, txn_type = Side(order), qty = order.Units,
            order_type = "LMT", product = "M", validity = order.Leg == "Entry" ? "IOC" : "DAY", price = Paise(order.LimitPrice)
        });
        var result = await Gateway.SendAsync(HttpMethod.Post, "/v1/orders", ct, body,
            HttpStatusCode.Created, order.Leg == "Entry");
        var ids = result.GetProperty("order_ids").EnumerateArray().Select(x => Id(x.GetString())).ToArray();
        Require(ids.Length != 0 && ids.Distinct().Count() == ids.Length);
        return ids;
    }

    public override async Task CancelAsync(string orderId, CancellationToken ct) =>
        await Gateway.SendAsync(HttpMethod.Delete, $"/v1/orders/{Id(orderId)}", ct, expected: HttpStatusCode.NoContent);

    public override async Task<int> NetAsync(string symbol, CancellationToken ct) =>
        Units((await Gateway.SendAsync(HttpMethod.Get, "/v1/positions", ct)).GetProperty("positions"),
            symbol, "exchange_segment", "symbol", "M", "net_qty");

    private static string Side(ExecutionOrder order) => order.Leg == "Entry" ? "B" : "S";

    public override async Task<OrderSnapshot> InspectAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var observed = await ReadAsync(symbol, order, ct);
        Require(observed.Units == order.Units && observed.Type == "LMT" && observed.Price == order.LimitPrice);
        return observed.Snapshot;
    }

    internal async Task<OrderEvidence> ReadAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var path = $"/v1/orders/{Id(order.BrokerOrderId)}";
        void Verify(JsonElement row) => Require(Text(row, "order_id") == order.BrokerOrderId &&
            Text(row, "exchange_segment") == "NFO" && Text(row, "symbol") == symbol &&
            Text(row, "txn_type") == Side(order) && Text(row, "product") == "M");
        var status = await Gateway.SendAsync(HttpMethod.Get, path, ct);
        Verify(status);
        var units = status.GetProperty("qty").GetInt32();
        var filled = status.GetProperty("filled_qty").GetInt32();
        var type = Text(status, "order_type");
        var price = status.GetProperty("price").GetInt64() / 100m;
        var trigger = order.Leg == "Child" ? status.GetProperty("trigger_price").GetInt64() / 100m : 0;
        var placed = status.TryGetProperty("placed_at", out var placedAt) && placedAt.ValueKind == JsonValueKind.Number &&
            placedAt.GetInt64() > 0;
        Require(units > 0 && filled >= 0 && filled <= units && price > 0 && type is "LMT" or "SL-LMT");
        if (order.Leg == "Child") Require(Text(status, "validity") == "DAY");
        var trades = filled == 0 ? default : await Gateway.SendAsync(HttpMethod.Get, path + "/trades", ct);
        var fills = filled == 0 ? Array.Empty<ExecutionFill>() : trades.GetProperty("trades").EnumerateArray().Select(row =>
        {
            Verify(row);
            return new ExecutionFill(order.Id, Text(row, "exchange_trade_id"), row.GetProperty("qty").GetInt32(),
                row.GetProperty("price").GetInt64() / 100m,
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("traded_at").GetInt64()));
        }).ToArray();
        var state = Text(status, "status");
        Require(state is "Open" or "OpenPartial" or "PartialFilled" or "Completed" or "Cancelled" or "Rejected");
        return new(new(state, state is "PartialFilled" or "Completed" or "Cancelled" or "Rejected",
            filled, fills), type, units, price, trigger, placed);
    }
}
