using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MarketEdge.Portfolios.Worker.Execution;

// https://docs.sahi.com/api/v1/reference/orders/ and /portfolio/
internal sealed class SahiBroker(BrokerGateway gateway) : IndiaBroker(gateway)
{
    // trigger_price belongs to the traded symbol. It cannot express an index stop.
    public override bool SupportsProtection => false;

    public override async Task<string[]> PlaceAsync(string symbol, ExecutionOrder order, CancellationToken ct)
    {
        decimal price = order.LimitPrice * 100;
        Require(price > 0 && price == decimal.Truncate(price));
        var body = JsonContent.Create(new
        {
            exchange_segment = "NFO", symbol, txn_type = Side(order), qty = order.Units,
            order_type = "LMT", product = "M", validity = "DAY", price = checked((int)price)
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
        var path = $"/v1/orders/{Id(order.BrokerOrderId)}";
        void Verify(JsonElement row) => Require(Text(row, "order_id") == order.BrokerOrderId &&
            Text(row, "exchange_segment") == "NFO" && Text(row, "symbol") == symbol &&
            Text(row, "txn_type") == Side(order) && Text(row, "product") == "M");
        var status = await Gateway.SendAsync(HttpMethod.Get, path, ct);
        Verify(status);
        Require(status.GetProperty("qty").GetInt32() == order.Units && Text(status, "order_type") == "LMT" &&
            status.GetProperty("price").GetInt64() == order.LimitPrice * 100);
        var trades = await Gateway.SendAsync(HttpMethod.Get, path + "/trades", ct);
        var fills = trades.GetProperty("trades").EnumerateArray().Select(row =>
        {
            Verify(row);
            return new ExecutionFill(order.Id, Text(row, "exchange_trade_id"), row.GetProperty("qty").GetInt32(),
                row.GetProperty("price").GetInt64() / 100m,
                DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("traded_at").GetInt64()));
        }).ToArray();
        var state = Text(status, "status");
        Require(state is "Open" or "OpenPartial" or "PartialFilled" or "Completed" or "Cancelled" or "Rejected");
        return new(state, state is "PartialFilled" or "Completed" or "Cancelled" or "Rejected",
            status.GetProperty("filled_qty").GetInt32(), fills);
    }
}
