using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Portfolios.Worker.Execution;

public sealed class SahiExecutionTests
{
    [Fact]
    public void Levels_use_average_fill_and_round_away_from_entry_to_valid_option_ticks()
    {
        var permission = new Authorization { Broker = "sahi", BrokerUserId = "test", PolicyVersion = "test",
            StopPercent = 15, TargetPercent = 20, LimitOffset = .07m };
        Assert.True(SahiBroker.Prices(permission, 100.025m, .05m, out var prices));
        Assert.Equal(new SahiBroker.Levels(85m, 84.90m, 120.05m), prices);
        Assert.False(SahiBroker.Prices(permission, .10m, .05m, out _));
        Assert.False(SahiBroker.Prices(permission, 100m, .001m, out _));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("stop")]
    [InlineData("lost-ack")]
    [InlineData("revoke")]
    [InlineData("unfilled-target")]
    [InlineData("competing-sell")]
    [InlineData("stale-quote")]
    [InlineData("lost-modification")]
    public async Task Broker_stop_and_worker_target_use_one_premium_sell(string scenario)
    {
        var f = new ExecutionFixture();
        var owner = new PortfolioActor(f.Day.TenantId, f.Day.OwnerId);
        var http = new SahiHttp(f) { LoseAck = scenario == "lost-ack" };
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<MarketEdgeDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<TimeProvider>(f);
        services.AddSingleton<IConfiguration>(new ConfigurationManager());
        services.AddScoped<BrokerSessions>();
        services.AddScalpFeeds();
        services.AddHttpClient(nameof(ScalpFeed)).ConfigurePrimaryHttpMessageHandler(() => http);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<BrokerSessions>();
        var view = await sessions.ConfigureAsync(owner, null, new("sahi", "My Sahi", "pk_test", "sahi_sk_test", false), default);
        var account = await sessions.GetAsync(owner, view.Id, default);
        await sessions.ConnectAsync(account, new("S01", "order-token", f.GetUtcNow().AddHours(4), true), default);
        var policy = new LiveTrading { Enabled = true, SahiVerified = true, RegisteredEgress = true,
            SahiAccountId = view.Id, MaxEntries = 2, MaxLots = 3, MaxUnits = 200, MaxDebit = 6000,
            MaxDailyLoss = 6000, StopPercent = 15, SahiTargetPercent = 20, LimitOffset = .05m,
            EmergencyDiscountPercent = 2, PolicyVersion = "test" };
        Assert.NotNull(policy.Blocker("sahi", Guid.NewGuid()));
        Assert.NotNull(policy.Blocker("zerodha", view.Id));
        await using var db = f.CreateDbContext();
        var selection = new LiveSelection { AccountId = view.Id, Lots = 2, PortfolioId = f.Day.PortfolioId,
            TenantId = owner.TenantId, OwnerId = owner.PrincipalId, Version = Guid.NewGuid() };
        db.AddRange(account, selection);
        await db.SaveChangesAsync();
        var version = await f.Commands(db).ApproveAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, account.Id,
            new(account.Version, 2, 2, 6000, 6000, "test", f.GetUtcNow().AddHours(2)), default, selection, 15, .05m, 20);
        var signal = f.NewSignal();
        var run = new ScalpRun { PortfolioId = f.Day.PortfolioId, Session = f.Day.SessionDate, Status = "running",
            ModelName = "test", Deployment = "test", OpenTrade = true, LeaseUntil = f.GetUtcNow().AddMinutes(1) };
        var decision = new LiveDecision(signal.Id, run.Id, 1, signal.SignalAt, signal.SignalAt, signal.Expiry,
            signal.Strike, signal.Right, signal.LotSize, 24980m);
        db.AddRange(run, decision, new PortfolioAutomation { PortfolioId = f.Day.PortfolioId, TenantId = owner.TenantId,
            Session = f.Day.SessionDate, StartedAt = signal.SignalAt.AddMinutes(-5) });
        await db.SaveChangesAsync();
        var access = new MarketEdgeAccess(owner.TenantId, owner.PrincipalId);
        async Task<ExecutionResult> Process(ExecutionKey? key = null)
        {
            var approval = await db.Approved(f.Day).AsNoTracking().SingleAsync();
            var route = await db.ConnectedAsync(f.Day, view.Id, f.GetUtcNow(), default);
            using var live = new LiveAccount(scope.ServiceProvider, route!, approval, key == null ? decision : null, policy, access, f);
            await live.PrepareAsync(default);
            return await new IndiaExecution(f, f, live, live).RunAsync(approval, key == null ? signal : null, key, false, default);
        }
        var entry = await Process();
        Assert.Single(http.Sells);
        Assert.Equal(8500, http.Sells[0].GetProperty("trigger_price").GetInt32());
        Assert.Equal(8495, http.Sells[0].GetProperty("price").GetInt32());
        Assert.Equal(25, http.Sells[0].GetProperty("qty").GetInt32());
        if (http.LoseAck)
        {
            Assert.Equal("ReconciliationRequired", entry.State);
            Assert.Equal("ProtectionUnknown", (await Process(entry.Key)).State);
            Assert.Single(http.Sells);
            return;
        }
        Assert.Equal("Protected", entry.State);
        Assert.Equal(120m, (await db.Set<Protection>().SingleAsync()).TargetTrigger);
        http.Premium = 12000;
        if (scenario == "revoke")
        {
            await f.Commands(db).RevokeAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, account.Id, version, default);
            Assert.Equal("Protected", (await Process(entry.Key)).State);
            Assert.Empty(http.Changes);
            return;
        }
        if (scenario != "stop")
        {
            if (scenario == "stale-quote")
            {
                http.OldQuote = true;
                Assert.Equal("ReconciliationRequired", (await Process(entry.Key)).State);
                Assert.Empty(http.Changes);
                Assert.Single(http.Sells);
                return;
            }
            http.Bid = 11995;
            Assert.Equal("Protected", (await Process(entry.Key)).State);
            Assert.Empty(http.Changes);
            http.Bid = 12000;
            if (scenario == "competing-sell")
            {
                http.Competing = true;
                Assert.Equal("TargetBlocked", (await Process(entry.Key)).State);
                Assert.Empty(http.Changes);
                return;
            }
            if (scenario == "lost-modification")
            {
                http.LoseModify = true;
                Assert.Equal("ReconciliationRequired", (await Process(entry.Key)).State);
                Assert.Equal("ModificationUnconfirmed", (await Process(entry.Key)).State);
                Assert.Single(http.Changes);
                Assert.Single(http.Sells);
                return;
            }
            Assert.Equal("TargetRequested", (await Process(entry.Key)).State);
            Assert.Equal(12000, Assert.Single(http.Changes).GetProperty("price").GetInt32());
            if (scenario == "unfilled-target")
            {
                Assert.Equal("StopRequested", (await Process(entry.Key)).State);
                Assert.Equal(8500, http.Changes[1].GetProperty("trigger_price").GetInt32());
                http.Premium = http.Bid = 10500;
                Assert.Equal("Protected", (await Process(entry.Key)).State);
            }
        }
        http.Sold = true;
        Assert.Equal("Flat", (await Process(entry.Key)).State);
        Assert.Single(http.Sells);
        Assert.Equal(scenario == "target" ? 500m : -376.25m,
            (await db.Set<ExecutionIntent>().AsNoTracking().SingleAsync()).GrossInr);
    }

    private sealed class SahiHttp(ExecutionFixture clock) : HttpMessageHandler
    {
        private const string SellId = "26101900133912345678";
        private const string Symbol = "NIFTY21DEC26C25000";
        public List<JsonElement> Sells { get; } = [];
        public List<JsonElement> Changes { get; } = [];
        public bool Sold, LoseAck, LoseModify, Competing, OldQuote;
        public int Premium = 10000, Bid = 9995;
        private bool Target => !LoseModify && Changes.Count > 0 && Changes[^1].GetProperty("order_type").ValueEquals("LMT");
        private static HttpResponseMessage Reply(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "assets.sahi.com")
            {
                Assert.Null(request.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new StringContent("""
                    id,symbol,company_name,underlying_symbol,exchange,segment,instrument_type,option_type,expiry_date,strike_price,lot_size,tick_size,freeze_quantity
                    10854,,Nifty 50,,NSE,NSE,IDX,,,,,,
                    22,NIFTY21DEC26C25000,,NIFTY,NSE,NFO,OPTIDX,CE,21-12-2026,25000,25,0.05,100
                    """) };
            }
            Assert.Equal("direct.sahi.com", uri.Host);
            Assert.Equal("Bearer order-token", request.Headers.Authorization?.ToString());
            var path = uri.PathAndQuery;
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (path == "/v1/profile") return Reply(new { user_id = "S01" });
            if (path == "/v1/funds") return Reply(new { available = new { options_buying = new { equity_fno = 600000 } } });
            if (path == "/v1/marketdata/quotes?i=22") return Reply(new { data = new Dictionary<string, object>
            {
                ["22"] = new { last_trade_price = Premium, last_trade_time = OldQuote ? now - 4000 : now,
                    best_buys = new[] { new { price = Bid, qty = 50 } }, best_sells = new[] { new { price = Premium, qty = 50 } } }
            } });
            if (path == "/v1/positions") return Reply(new { positions = new[] {
                new { exchange_segment = "NFO", symbol = Symbol, product = "M", net_qty = Sold || !Entered ? 0 : 25 } } });
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/v1/orders", path);
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(Symbol, body.GetProperty("symbol").GetString());
                if (body.GetProperty("txn_type").ValueEquals("B"))
                {
                    Assert.False(Entered);
                    Assert.Equal("IOC", body.GetProperty("validity").GetString());
                    Assert.Equal(50, body.GetProperty("qty").GetInt32());
                    Entered = true;
                    return Reply(new { order_ids = new[] { "100" } }, HttpStatusCode.Created);
                }
                Assert.Equal("SL-LMT", body.GetProperty("order_type").GetString());
                Sells.Add(body);
                if (LoseAck) throw new TimeoutException();
                return Reply(new { order_ids = new[] { SellId } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal($"/v1/orders/{SellId}", path);
                Changes.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
                if (LoseModify) throw new TimeoutException();
                return Reply(new { order_id = SellId });
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            var buy = path.StartsWith("/v1/orders/100", StringComparison.Ordinal);
            var id = buy ? "100" : SellId;
            var type = buy || Target ? "LMT" : "SL-LMT";
            var price = buy ? 10000 : Target ? 12000 : 8495;
            var order = new { order_id = id, exchange_segment = "NFO", symbol = Symbol, product = "M",
                txn_type = buy ? "B" : "S", qty = buy ? 50 : 25, filled_qty = buy || Sold ? 25 : 0,
                price, trigger_price = type == "SL-LMT" ? 8500 : 0, order_type = type, placed_at = now, validity = "DAY",
                status = buy ? "PartialFilled" : Sold ? "Completed" : "Open" };
            if (path == "/v1/orders") return Reply(new { orders = Sells.Count == 0 ? Array.Empty<object>() :
                Competing ? new object[] { order, order with { order_id = "400" } } : [order] });
            if (path == $"/v1/orders/{id}") return Reply(order);
            Assert.Equal($"/v1/orders/{id}/trades", path);
            return Reply(new { trades = new[] { new { order_id = id, exchange_segment = "NFO", symbol = Symbol,
                product = "M", txn_type = buy ? "B" : "S", qty = 25, price, exchange_trade_id = "1", traded_at = now } } });
        }
        private bool Entered { get; set; }
    }
}
