using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Portfolios.Worker.Execution;

internal interface ILiveStop
{
    Task<bool> CurrentAsync(ExecutionLedger db, CancellationToken ct);
    Task<decimal> LastAsync(string symbol, CancellationToken ct);
    Task<decimal> EmergencyLimitAsync(ExecutionIntent intent, CancellationToken ct);
    Task<bool> ClearToExitAsync(string symbol, CancellationToken ct);
    Task<decimal?> ExternalSalesAsync(ExecutionIntent intent, ExecutionOrder entry, int net, CancellationToken ct);
}

// One verified account and one decision (or outstanding intent) per scope.
internal sealed partial class LiveAccount(IServiceProvider services, BrokerRoute route, Authorization consent, LiveDecision? decision,
    LiveTrading policy, MarketEdgeAccess access, TimeProvider clock) : IExecutionTransport, IExecutionPolicy, ILiveStop, IDisposable
{
    private readonly BrokerSessions sessions = services.GetRequiredService<BrokerSessions>();
    private readonly HttpClient client = services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ScalpFeed));
    private readonly PortfolioActor owner = new(route.Day.TenantId, route.Day.OwnerId);
    private BrokerAccount? account;
    private AuthenticationHeaderValue? header;
    private EntryPlan? plan;
    private bool verified;

    public void Dispose() => client.Dispose();

    public async Task<bool> CurrentAsync(ExecutionLedger db, CancellationToken ct) =>
        policy.Matches(consent) && route.SessionVersion == consent.SessionVersion &&
        await db.Set<LiveSelection>().AnyAsync(s => s.TenantId == consent.TenantId && s.OwnerId == consent.OwnerId &&
            s.AccountId == consent.AccountId && s.PortfolioId == consent.PortfolioId && s.Version == consent.SelectionVersion &&
            s.Lots == consent.Lots, ct) &&
        await db.Set<Authorization>().AnyAsync(a => a.Id == consent.Id && a.Version == consent.Version &&
            a.RevokedAt == null && a.ExpiresAt > clock.GetUtcNow(), ct) &&
        await LiveTrading.RunningAsync(db, access, consent.Day, clock.GetUtcNow(), ct, decision?.Id);

    private async Task<JsonElement> GetAsync(string path, CancellationToken ct, JsonValueKind expected = JsonValueKind.Object)
    {
        await sessions.CheckAsync(account!, ct, route.AccountId);
        return await KiteRead.GetDataAsync(client, KiteRead.Origin + path, header!, ct, 2 * 1024 * 1024, expected);
    }

    internal async Task PrepareAsync(CancellationToken ct)
    {
        if (!policy.Verified(route.Broker, route.AccountId) || !policy.RegisteredEgress || consent.SelectionVersion == null ||
            consent.Broker != route.Broker || consent.AccountId != route.AccountId || consent.BrokerUserId != route.UserId || consent.Day != route.Day)
            throw new InvalidOperationException("Trading account unavailable.");
        var sahi = route.Broker == "sahi";
        var session = await sessions.DataAsync(owner, ct, route.AccountId, requireSahiOrders: sahi);
        account = session.Account;
        if (account.Version != route.SessionVersion || account.BrokerUserId != route.UserId || account.Broker != route.Broker)
            throw new InvalidOperationException("Trading session changed.");
        if (sahi)
        {
            header = new("Bearer", session.Token);
            if (decision != null && (await SahiReadAsync("/v1/profile", ct)).GetProperty("user_id").GetString() != route.UserId)
                throw new InvalidOperationException("Sahi identity changed.");
        }
        else
        {
            header = new("token", $"{session.Key}:{session.Token}");
            var profile = await GetAsync("/user/profile", ct);
            if (profile.GetProperty("user_id").GetString() != route.UserId ||
                !profile.GetProperty("exchanges").EnumerateArray().Any(x => x.ValueEquals("NFO")) ||
                !profile.GetProperty("products").EnumerateArray().Any(x => x.ValueEquals("NRML")))
                throw new InvalidOperationException("NFO permission unavailable.");
        }
        verified = true;
        if (decision == null) return;
        var feed = (ScalpFeed)services.GetRequiredService<IScalpFeed>();
        var selected = await FeedAccount.OpenAsync(services, owner, route.AccountId, ct);
        var contracts = await feed.ContractsAsync(selected, consent.SessionDate, ct);
        var instrument = contracts.HistoricalAtm(decision.Expiry, decision.Strike, decision.Right);
        if (instrument.Strike != decision.Strike || instrument.LotSize != decision.LotSize || decision.NiftyStop <= 0)
            throw new InvalidDataException();
        var symbol = instrument.Symbol;
        if (!await ClearToExitAsync(symbol, ct)) return;
        if (sahi)
        {
            plan = await SahiEntryAsync(instrument, decision, contracts.MaxUnits(instrument, policy.MaxUnits), ct);
            return;
        }
        var margins = await GetAsync("/user/margins/equity", ct);
        var funds = Math.Min(margins.GetProperty("net").GetDecimal(), margins.GetProperty("available").GetProperty("cash").GetDecimal());
        var quote = await QuoteAsync(symbol, ct);
        var offer = quote.GetProperty("depth").GetProperty("sell")[0];
        var price = offer.GetProperty("price").GetDecimal();
        var units = checked(consent.Lots * instrument.LotSize);
        if (quote.GetProperty("instrument_token").GetInt64().ToString(CultureInfo.InvariantCulture) != instrument.InstrumentId ||
            offer.GetProperty("quantity").GetInt32() < units || !StopPrices(consent, price, instrument.TickSize, out _, out _)) return;
        var debit = price * units;
        plan = new(route, decision.Id, consent.PolicyVersion, clock.GetUtcNow(), "NIFTY", "NFO", symbol, instrument.InstrumentId,
            instrument.Expiry, instrument.Strike, instrument.Right, instrument.LotSize, instrument.TickSize, policy.MaxUnits,
            price, price, debit, funds, debit, consent.MaxDailyLoss, true, true);
    }

    public async Task<bool> ClearToExitAsync(string symbol, CancellationToken ct)
    {
        if (route.Broker == "sahi")
        {
            var book = await SahiReadAsync("/v1/orders", ct);
            return !book.GetProperty("orders").EnumerateArray().Any(o => o.GetProperty("symbol").GetString() == symbol &&
                o.GetProperty("status").GetString() is not ("Cancelled" or "Rejected" or "Completed" or "PartialFilled"));
        }
        var orders = await GetAsync("/orders", ct, JsonValueKind.Array);
        if (orders.EnumerateArray().Any(o => o.GetProperty("tradingsymbol").GetString() == symbol &&
            o.GetProperty("status").GetString() is not ("CANCELLED" or "REJECTED" or "COMPLETE"))) return false;
        var triggers = await GetAsync("/gtt/triggers", ct, JsonValueKind.Array);
        return !triggers.EnumerateArray().Any(t => t.GetProperty("status").ValueEquals("active") &&
            t.GetProperty("condition").GetProperty("tradingsymbol").GetString() == symbol);
    }

    private async Task<JsonElement> QuoteAsync(string symbol, CancellationToken ct)
    {
        var key = "NFO:" + symbol;
        var data = await GetAsync("/quote?i=" + Uri.EscapeDataString(key), ct);
        var quote = data.GetProperty(key);
        var at = DateTime.ParseExact(quote.GetProperty("timestamp").GetString()!, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var time = new DateTimeOffset(at, IndiaDay.Ist);
        if (!QuoteBook.Fresh(time, clock.GetUtcNow())) throw new InvalidDataException("Stale broker quote.");
        return quote;
    }

    public async Task<decimal> LastAsync(string symbol, CancellationToken ct) =>
        (await QuoteAsync(symbol, ct)).GetProperty("last_price").GetDecimal();

    public async Task<decimal?> ExternalSalesAsync(ExecutionIntent intent, ExecutionOrder entry, int net, CancellationToken ct)
    {
        if (net < 0 || net >= entry.Filled || entry.Fills.Count == 0 || IndiaDay.Date(clock.GetUtcNow()) != consent.SessionDate)
            return null;
        if (route.Broker == "sahi") return await SahiExternalSalesAsync(intent, entry, net, ct);
        var trades = await GetAsync("/trades", ct, JsonValueKind.Array);
        var seen = new HashSet<string>();
        var sold = 0;
        decimal credit = 0;
        foreach (var row in trades.EnumerateArray())
        {
            if (!row.GetProperty("exchange").ValueEquals("NFO") || row.GetProperty("tradingsymbol").GetString() != intent.Symbol)
                continue;
            var at = DateTime.ParseExact(row.GetProperty("fill_timestamp").GetString()!, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            if (new DateTimeOffset(at, IndiaDay.Ist) < entry.Fills.Min(f => f.FilledAt) ||
                row.GetProperty("order_id").GetString() == entry.BrokerOrderId) continue;
            if (!row.GetProperty("product").ValueEquals("NRML") || !row.GetProperty("transaction_type").ValueEquals("SELL") ||
                !seen.Add(row.GetProperty("trade_id").GetString()!)) return null;
            var units = row.GetProperty("quantity").GetInt32();
            var price = row.GetProperty("average_price").GetDecimal();
            if (units <= 0 || price <= 0) return null;
            sold = checked(sold + units);
            credit += units * price;
        }
        return sold == entry.Filled - net ? credit : null;
    }

    internal static bool StopPrices(Authorization consent, decimal average, decimal tick, out decimal trigger, out decimal limit)
    {
        trigger = limit = 0m;
        if (tick <= 0 || consent.StopPercent is not (> 0 and < 100) || consent.LimitOffset is not > 0) return false;
        trigger = decimal.Floor(average * (1 - consent.StopPercent.Value / 100m) / tick) * tick;
        limit = decimal.Floor((trigger - consent.LimitOffset.Value) / tick) * tick;
        return limit > 0 && limit < trigger && trigger < average;
    }

    public EntryPlan? Entry(BrokerRoute current, Authorization approval, IndiaSignal signal) =>
        current == route && consent.Id == approval.Id && signal.Id == decision?.Id ? plan : null;
    public OcoPlan? Protection(BrokerRoute current, string version, ExecutionIntent position, int units, decimal average) =>
        throw new NotSupportedException("Live execution uses a single protective stop.");
    public decimal? ExitLimit(BrokerRoute current, string version, ExecutionIntent position, int units) =>
        throw new NotSupportedException("Only an emergency exit is permitted.");

    public async Task<decimal> EmergencyLimitAsync(ExecutionIntent intent, CancellationToken ct)
    {
        if (policy.EmergencyDiscountPercent is <= 0 or >= 100) throw new InvalidOperationException("Missing emergency limit.");
        var bid = route.Broker == "sahi" ? (await SahiQuoteAsync(intent.InstrumentId, ct)).Bid :
            (await QuoteAsync(intent.Symbol, ct)).GetProperty("depth").GetProperty("buy")[0].GetProperty("price").GetDecimal();
        return decimal.Floor(bid * (1 - policy.EmergencyDiscountPercent / 100) / intent.TickSize) * intent.TickSize;
    }

    public Task<BrokerPermission?> VerifyAsync(BrokerRoute current, CancellationToken ct) =>
        Task.FromResult<BrokerPermission?>(current == route && account != null && header != null && verified &&
            policy.Verified(route.Broker, route.AccountId)
            ? new(route, ReadOrdersAndPositions: verified, WriteOrders: verified,
                RegisteredEgress: policy.RegisteredEgress, BrokerRequirementsMet: verified,
                NfoCarryForward: verified, OptionProtection: verified) : null);

    public async Task<HttpResponseMessage> SendAsync(BrokerRoute current, HttpRequestMessage request, CancellationToken ct)
    {
        if (current != route || request.RequestUri is not { IsAbsoluteUri: false } path ||
            !path.OriginalString.StartsWith('/') || path.OriginalString.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid broker request.");
        await sessions.CheckAsync(account!, ct, route.AccountId);
        request.RequestUri = new Uri((route.Broker == "sahi" ? SahiOrigin : KiteRead.Origin) + path.OriginalString);
        request.Headers.Authorization = header;
        return await client.SendAsync(request, ct);
    }
}
