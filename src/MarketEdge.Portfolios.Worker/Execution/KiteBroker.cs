using System.Globalization;
using System.Text.Json;

namespace MarketEdge.Portfolios.Worker.Execution;

// https://kite.trade/docs/connect/v3/{orders,portfolio,gtt}/
internal sealed class KiteBroker(BrokerGateway gateway) : IndiaBroker(gateway)
{
    public override bool SupportsProtection => true;

    private static string Side(ExecutionOrder order) => order.Leg == "Entry" ? "BUY" : "SELL";
    private static bool Instrument(JsonElement row, string symbol) =>
        Text(row, "exchange") == "NFO" && Text(row, "tradingsymbol") == symbol;

    public override async Task<string[]> PlaceAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["exchange"] = "NFO", ["tradingsymbol"] = symbol, ["product"] = "NRML",
            ["transaction_type"] = Side(order), ["order_type"] = "LIMIT", ["validity"] = "DAY",
            ["quantity"] = order.Units.ToString(CultureInfo.InvariantCulture),
            ["price"] = order.LimitPrice.ToString(CultureInfo.InvariantCulture), ["tag"] = order.Tag
        });
        var data = await Gateway.SendAsync(HttpMethod.Post, "/orders/regular", ct, body, entry: order.Leg == "Entry");
        Require(!data.TryGetProperty("children", out _));
        return [Id(Text(data, "order_id"))];
    }

    public override async Task CancelAsync(string orderId, CancellationToken ct)
    {
        var data = await Gateway.SendAsync(HttpMethod.Delete, $"/orders/regular/{Id(orderId)}", ct);
        Require(Text(data, "order_id") == orderId);
    }

    public override async Task<int> NetAsync(string symbol, CancellationToken ct) =>
        Units((await Gateway.SendAsync(HttpMethod.Get, "/portfolio/positions", ct)).GetProperty("net"),
            symbol, "exchange", "tradingsymbol", "NRML", "quantity");

    private static void VerifyOrder(JsonElement row, string symbol, ExecutionOrder order) =>
        Require(Instrument(row, symbol) && Text(row, "product") == "NRML" &&
            Text(row, "transaction_type") == Side(order) && Text(row, "order_type") == "LIMIT" &&
            row.GetProperty("price").GetDecimal() == order.LimitPrice &&
            row.GetProperty("quantity").GetInt32() == order.Units &&
            (order.Leg == "Child" || Text(row, "tag") == order.Tag));

    public override async Task<string?> RecoverAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var book = await Gateway.SendAsync(HttpMethod.Get, "/orders", ct);
        var matches = book.EnumerateArray().Where(row =>
            row.TryGetProperty("tag", out var tag) && tag.GetString() == order.Tag).ToArray();
        if (matches.Length != 1) return null;
        VerifyOrder(matches[0], symbol, order);
        return Id(Text(matches[0], "order_id"));
    }

    public override async Task<OrderSnapshot> InspectAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        var path = $"/orders/{Id(order.BrokerOrderId)}";
        var history = await Gateway.SendAsync(HttpMethod.Get, path, ct);
        var status = history.EnumerateArray().Last();
        VerifyOrder(status, symbol, order);
        Require(Text(status, "order_id") == order.BrokerOrderId);
        var trades = await Gateway.SendAsync(HttpMethod.Get, path + "/trades", ct);
        var fills = trades.EnumerateArray().Select(row =>
        {
            Require(Instrument(row, symbol) && Text(row, "order_id") == order.BrokerOrderId &&
                Text(row, "product") == "NRML" && Text(row, "transaction_type") == Side(order));
            var time = DateTime.ParseExact(Text(row, "fill_timestamp"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return new ExecutionFill(order.Id, Text(row, "trade_id"), row.GetProperty("quantity").GetInt32(),
                row.GetProperty("average_price").GetDecimal(), new DateTimeOffset(time, IndiaDay.Ist).ToUniversalTime());
        }).ToArray();
        var state = Text(status, "status");
        Require(state is "OPEN" or "COMPLETE" or "CANCELLED" or "REJECTED" or "OPEN PENDING" or "CANCEL PENDING");
        return new(state, state is "COMPLETE" or "CANCELLED" or "REJECTED",
            status.GetProperty("filled_quantity").GetInt32(), fills);
    }

    public override async Task<long> ProtectAsync(string symbol, Protection protection, CancellationToken ct)
    {
        var single = protection.TargetTrigger == null;
        var prices = single ? new[] { protection.StopLimit } : [protection.StopLimit, protection.TargetLimit!.Value];
        var condition = new
        {
            exchange = "NFO", tradingsymbol = symbol, last_price = protection.LastPrice,
            trigger_values = single ? new[] { protection.StopTrigger } : [protection.StopTrigger, protection.TargetTrigger!.Value]
        };
        var legs = prices.Select(price => new
        {
            exchange = "NFO", tradingsymbol = symbol, transaction_type = "SELL", order_type = "LIMIT",
            product = "NRML", quantity = protection.Units, price
        });
        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["type"] = single ? "single" : "two-leg", ["condition"] = JsonSerializer.Serialize(condition), ["orders"] = JsonSerializer.Serialize(legs)
        });
        var data = protection.TriggerId is long existing
            ? await Gateway.SendAsync(HttpMethod.Put, $"/gtt/triggers/{existing}", ct, body)
            : await Gateway.SendAsync(HttpMethod.Post, "/gtt/triggers", ct, body);
        var id = data.GetProperty("trigger_id").GetInt64();
        Require(id > 0 && (protection.TriggerId == null || protection.TriggerId == id));
        return id;
    }

    public override async Task CancelTriggerAsync(long triggerId, CancellationToken ct)
    {
        var data = await Gateway.SendAsync(HttpMethod.Delete, $"/gtt/triggers/{triggerId}", ct);
        Require(data.GetProperty("trigger_id").GetInt64() == triggerId);
    }

    public override async Task<TriggerSnapshot> TriggerAsync(string symbol, Protection protection, CancellationToken ct)
    {
        Require(protection.TriggerId > 0);
        var data = await Gateway.SendAsync(HttpMethod.Get, $"/gtt/triggers/{protection.TriggerId}", ct);
        var condition = data.GetProperty("condition");
        var values = condition.GetProperty("trigger_values");
        var orders = data.GetProperty("orders");
        var status = Text(data, "status");
        var count = protection.TargetTrigger == null ? 1 : 2;
        Require(data.GetProperty("id").GetInt64() == protection.TriggerId &&
            Text(data, "user_id") == Gateway.Route.UserId && Text(data, "type") == (count == 1 ? "single" : "two-leg") &&
            Instrument(condition, symbol) && values.GetArrayLength() == count && orders.GetArrayLength() == count &&
            values[0].GetDecimal() == protection.StopTrigger && (count == 1 || values[1].GetDecimal() == protection.TargetTrigger));

        string? child = null;
        decimal? childLimit = null;
        for (var i = 0; i < count; i++)
        {
            var leg = orders[i];
            var price = i == 0 ? protection.StopLimit : protection.TargetLimit;
            Require(Instrument(leg, symbol) && Text(leg, "transaction_type") == "SELL" &&
                Text(leg, "product") == "NRML" && Text(leg, "order_type") == "LIMIT" &&
                leg.GetProperty("quantity").GetInt32() == protection.Units && leg.GetProperty("price").GetDecimal() == price);
            var result = leg.GetProperty("result");
            if (result.ValueKind == JsonValueKind.Null) continue;
            Require(status == "triggered" && child is null && Text(result, "account_id") == Gateway.Route.UserId);
            var placed = result.GetProperty("order_result");
            Require(Text(placed, "status") == "success");
            child = Id(Text(placed, "order_id"));
            childLimit = price;
        }
        return new(status, child, childLimit);
    }
}
