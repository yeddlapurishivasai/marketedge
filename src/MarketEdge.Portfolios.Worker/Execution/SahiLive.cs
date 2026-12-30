using System.Text.Json;
using MarketEdge.Api.Services.Scalping;

namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed record SahiPremium(decimal Last, decimal Bid, int BidUnits, decimal Ask, int AskUnits, DateTimeOffset At)
{
    internal static SahiPremium Read(JsonElement response, string instrumentId, DateTimeOffset now)
    {
        var quote = response.GetProperty("data").GetProperty(instrumentId);
        var time = DateTimeOffset.FromUnixTimeMilliseconds(quote.GetProperty("last_trade_time").GetInt64());
        var last = quote.GetProperty("last_trade_price").GetInt64() / 100m;
        if (!QuoteBook.Fresh(time, now) || last <= 0) throw new InvalidDataException("Invalid Sahi option quote.");
        (decimal Price, int Units) Level(string side)
        {
            var levels = quote.GetProperty(side);
            return levels.GetArrayLength() == 0 ? (0, 0) :
                (levels[0].GetProperty("price").GetInt64() / 100m, levels[0].GetProperty("qty").GetInt32());
        }
        var bid = Level("best_buys");
        var ask = Level("best_sells");
        if (ask.Price > 0 && bid.Price > ask.Price) throw new InvalidDataException("Crossed Sahi option quote.");
        return new(last, bid.Price, bid.Units, ask.Price, ask.Units, time);
    }
}

internal sealed partial class LiveAccount
{
    private const string SahiOrigin = "https://direct.sahi.com";

    private async Task<JsonElement> SahiReadAsync(string path, CancellationToken ct)
    {
        await sessions.CheckAsync(account!, ct, route.AccountId);
        using var request = new HttpRequestMessage(HttpMethod.Get, SahiOrigin + path);
        request.Headers.Authorization = header;
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        await sessions.CheckAsync(account!, ct, route.AccountId);
        return doc.RootElement.Clone();
    }

    private async Task<SahiPremium> SahiQuoteAsync(string instrumentId, CancellationToken ct) =>
        SahiPremium.Read(await SahiReadAsync("/v1/marketdata/quotes?i=" + Uri.EscapeDataString(instrumentId), ct),
            instrumentId, clock.GetUtcNow());

    private async Task<EntryPlan?> SahiEntryAsync(OptionContract instrument, LiveDecision signal, int max, CancellationToken ct)
    {
        var units = checked(consent.Lots * instrument.LotSize);
        if (units > max || consent.TargetPercent is not > 0) return null;
        var funds = (await SahiReadAsync("/v1/funds", ct)).GetProperty("available").GetProperty("options_buying")
            .GetProperty("equity_fno").GetInt64() / 100m;
        var quote = await SahiQuoteAsync(instrument.InstrumentId, ct);
        if (quote.AskUnits < units || quote.Bid <= 0 || quote.BidUnits <= 0 ||
            !SahiBroker.Prices(consent, quote.Ask, instrument.TickSize, out var prices) || quote.Last <= prices.Trigger)
            return null;
        var debit = quote.Ask * units;
        return new(route, signal.Id, consent.PolicyVersion, quote.At, "NIFTY", "NFO", instrument.Symbol,
            instrument.InstrumentId, instrument.Expiry, instrument.Strike, instrument.Right, instrument.LotSize,
            instrument.TickSize, max, quote.Ask, quote.Ask, debit, funds, debit, consent.MaxDailyLoss, true, true);
    }

    private async Task<decimal?> SahiExternalSalesAsync(ExecutionIntent intent, ExecutionOrder entry, int net, CancellationToken ct)
    {
        var orders = (await SahiReadAsync("/v1/orders", ct)).GetProperty("orders");
        var first = entry.Fills.Min(f => f.FilledAt).ToUnixTimeMilliseconds();
        var sold = 0;
        var credit = 0m;
        var known = intent.Orders.Select(o => o.BrokerOrderId).ToHashSet();
        var seen = new HashSet<string>();
        foreach (var row in orders.EnumerateArray())
        {
            var id = row.GetProperty("order_id").GetString();
            if (!row.GetProperty("symbol").ValueEquals(intent.Symbol) || !row.GetProperty("exchange_segment").ValueEquals("NFO")
                || known.Contains(id) || row.GetProperty("created_at").GetInt64() < first) continue;
            if (string.IsNullOrWhiteSpace(id) || !id.All(char.IsAsciiDigit) || !seen.Add(id) ||
                !row.GetProperty("product").ValueEquals("M") || !row.GetProperty("txn_type").ValueEquals("S") ||
                row.GetProperty("status").GetString() is not ("Completed" or "PartialFilled" or "Cancelled" or "Rejected")) return null;
            var filled = row.GetProperty("filled_qty").GetInt32();
            if (filled == 0) continue;
            var trades = (await SahiReadAsync($"/v1/orders/{id}/trades", ct)).GetProperty("trades");
            var counted = 0;
            var tradeIds = new HashSet<string>();
            foreach (var trade in trades.EnumerateArray())
            {
                var qty = trade.GetProperty("qty").GetInt32();
                var price = trade.GetProperty("price").GetInt64();
                if (qty <= 0 || price <= 0 || !trade.GetProperty("order_id").ValueEquals(id) ||
                    !trade.GetProperty("symbol").ValueEquals(intent.Symbol) || !trade.GetProperty("txn_type").ValueEquals("S") ||
                    !trade.GetProperty("exchange_segment").ValueEquals("NFO") || !trade.GetProperty("product").ValueEquals("M") ||
                    trade.GetProperty("traded_at").GetInt64() < first ||
                    !tradeIds.Add(trade.GetProperty("exchange_trade_id").GetString()!)) return null;
                counted = checked(counted + qty);
                credit += qty * (price / 100m);
            }
            if (counted != filled) return null;
            sold = checked(sold + filled);
        }
        return sold + intent.Orders.Where(o => o.Leg != "Entry").Sum(o => o.Filled) == entry.Filled - net ? credit : null;
    }
}
