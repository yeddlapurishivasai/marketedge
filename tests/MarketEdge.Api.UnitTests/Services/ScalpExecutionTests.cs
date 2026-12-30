using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketEdge.Portfolios.Worker.Execution;

// This factory does not exist in the worker assembly.
internal sealed partial class IndiaExecution
{
    internal static IndiaExecution WithFixture(ExecutionFixture fixture, bool policy = true) =>
        new(fixture, fixture, fixture, policy ? fixture : null);
}

public sealed class ScalpExecutionTests
{
    private sealed class LiveFixture(ExecutionFixture f) : IExecutionTransport, ILiveStop
    {
        public bool Started = true;
        public bool RejectStop;
        public Task<BrokerPermission?> VerifyAsync(BrokerRoute route, CancellationToken ct) => f.VerifyAsync(route, ct);
        public Task<HttpResponseMessage> SendAsync(BrokerRoute route, HttpRequestMessage request, CancellationToken ct)
        {
            if (RejectStop && request.Method == HttpMethod.Post && request.RequestUri!.OriginalString == "/gtt/triggers")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            return f.SendAsync(route, request, ct);
        }
        public Task<bool> CurrentAsync(ExecutionLedger db, CancellationToken ct) => Task.FromResult(Started);
        public Task<decimal> LastAsync(string symbol, CancellationToken ct) => Task.FromResult(100m);
        public Task<decimal> EmergencyLimitAsync(ExecutionIntent intent, CancellationToken ct) => Task.FromResult(95m);
        public Task<bool> ClearToExitAsync(string symbol, CancellationToken ct) => Task.FromResult(true);
        public Task<decimal?> ExternalSalesAsync(ExecutionIntent intent, ExecutionOrder entry, int net, CancellationToken ct) =>
            Task.FromResult<decimal?>(null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_fill_uses_one_premium_stop_or_emergency_exit_and_stop_does_not_sell(bool reject)
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        await using var db = f.CreateDbContext();
        await f.Commands(db).ApproveAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, a.Id,
            new(a.Version, 2, 2, 6000, 5000, "fixture", f.GetUtcNow().AddHours(2)), default,
            new LiveSelection { Version = Guid.NewGuid() }, 15, .05m);
        var live = new LiveFixture(f) { RejectStop = reject };
        var runner = new IndiaExecution(f, f, live, f);
        f.Books[a.Id].Fill = 25;
        var result = Assert.Single(await runner.OnDailySignalAsync(f.NewSignal(), default));
        Assert.Equal(reject ? "ExitPending" : "Protected", result.State);
        live.Started = false;
        Assert.Equal(reject ? "Flat" : "Protected", (await runner.ReconcileAsync(result.Key!, false, default)).State);
        if (reject)
            Assert.Equal(25, Assert.Single(f.Books[a.Id].Orders, o => o.Side == "SELL").Units);
        else
        {
            Assert.Single(f.Books[a.Id].Orders);
            var stop = Assert.Single(f.Books[a.Id].Protection!.Value.EnumerateArray());
            Assert.Equal(25, stop.GetProperty("quantity").GetInt32());
            Assert.Equal(84.95m, stop.GetProperty("price").GetDecimal());
        }
    }

    [Fact]
    public async Task Open_partial_gets_a_stop_without_waiting_for_final_order_status()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        var book = f.Books[a.Id];
        book.Fill = 25;
        book.OpenPartial = true;
        await using var db = f.CreateDbContext();
        await f.Commands(db).ApproveAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, a.Id,
            new(a.Version, 2, 2, 6000, 5000, "fixture", f.GetUtcNow().AddHours(2)), default,
            new LiveSelection { Version = Guid.NewGuid() }, 15, .05m);
        var runner = new IndiaExecution(f, f, new LiveFixture(f), f);
        var result = Assert.Single(await runner.OnDailySignalAsync(f.NewSignal(), default));
        Assert.Equal("PartialEntryProtected", result.State);
        Assert.Equal(25, Assert.Single(book.Protection!.Value.EnumerateArray()).GetProperty("quantity").GetInt32());
        Assert.Single(f.Calls, c => c.Method == "DELETE" && c.Path == "/orders/regular/100");
        Assert.Equal("Protected", (await runner.ReconcileAsync(result.Key!, false, default)).State);
        Assert.Single(f.Calls, c => c.Method == "POST" && c.Path == "/gtt/triggers");
    }

    [Fact]
    public async Task Only_fresh_decisions_reach_independently_authorized_subscribers()
    {
        var f = new ExecutionFixture();
        await using var db = f.CreateDbContext();
        foreach (var user in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            var a = f.Link(owner: user);
            await f.Commands(db).ApproveAsync(f.Caller(user), f.Day.PortfolioId, f.Day.SessionDate, a.Id,
                new(a.Version, 1, 2, 3000, 5000, "fixture", f.GetUtcNow().AddHours(2)), default,
                new LiveSelection { Version = Guid.NewGuid() }, 15, .05m);
        }
        f.Advance(TimeSpan.FromSeconds(1));
        var run = new ScalpRun { PortfolioId = f.Day.PortfolioId, Session = f.Day.SessionDate, Status = "running",
            ModelName = "test", Deployment = "test", OpenTrade = true };
        var now = f.GetUtcNow();
        db.AddRange(run, new LiveDecision(Guid.NewGuid(), run.Id, 0, now, now, f.Day.SessionDate, 25000, "CE", 25, 24980));
        await db.SaveChangesAsync();
        Assert.Equal(2, (await ExecutionDispatcher.Entries(db, f.Day.TenantId, now).ToArrayAsync()).Select(w => w.Approval.OwnerId).Distinct().Count());
        Assert.Empty(await ExecutionDispatcher.Entries(db, Guid.NewGuid(), now).ToArrayAsync());
        Assert.Empty(await ExecutionDispatcher.Entries(db, f.Day.TenantId, now.AddSeconds(4)).ToArrayAsync());
        run.Simulation = true;
        await db.SaveChangesAsync();
        Assert.Empty(await ExecutionDispatcher.Entries(db, f.Day.TenantId, now).ToArrayAsync());
    }

    [Fact]
    public async Task Only_the_delegated_owner_can_approve_a_connected_account_for_an_India_day()
    {
        var f = new ExecutionFixture();
        var account = f.Link();
        var foreign = f.Link(owner: Guid.NewGuid());
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, caller: f.Caller(app: true)));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, caller: new ClaimsPrincipal()));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, caller: f.Caller(tenant: Guid.NewGuid())));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, caller: f.Caller(owner: Guid.NewGuid())));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(foreign));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, version: Guid.NewGuid()));
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account, portfolio: f.Us));
        await f.Approve(account);
        await Assert.ThrowsAsync<PortfolioError>(() => f.Approve(account));
        Assert.Empty(await f.Runner.OnDailySignalAsync(f.NewSignal() with { Day = f.Day with { PortfolioId = f.Us } }, default));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Deployment_policy_and_unknown_Sahi_protection_deny_before_dispatch()
    {
        var f = new ExecutionFixture();
        var sahi = f.Link("sahi");
        await f.Approve(sahi);
        var signal = f.NewSignal();
        Assert.Equal("Disabled", Assert.Single(await new IndiaExecution(f, f).OnDailySignalAsync(signal, default)).State);
        Assert.Equal("Disabled", Assert.Single(await IndiaExecution.WithFixture(f, false).OnDailySignalAsync(signal, default)).State);
        Assert.Equal("UnsupportedProtection", Assert.Single(await f.Runner.OnDailySignalAsync(signal, default)).State);
        Assert.Empty(f.Calls);
        await using var db = f.CreateDbContext();
        Assert.Empty(db.Set<ExecutionIntent>());
    }

    [Fact]
    public async Task New_signal_fans_out_once_with_isolated_lots_partial_fills_triggers_and_exits()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        var b = f.Link();
        var ignored = f.Link();
        var version = await f.Approve(a, lots: 2);
        await f.Approve(b, lots: 3);
        f.Books[a.Id].Fill = 25;
        var signal = f.NewSignal();
        var outcomes = await f.Runner.OnDailySignalAsync(signal, default);
        Assert.Equal(2, outcomes.Length);
        Assert.All(outcomes, x => Assert.Equal("Protected", x.State));
        Assert.Empty(f.Books[ignored.Id].Orders);
        Assert.Equal(50, Assert.Single(f.Books[a.Id].Orders).Units);
        Assert.Equal(75, Assert.Single(f.Books[b.Id].Orders).Units);
        Assert.Equal(25, f.Books[a.Id].Protection!.Value[0].GetProperty("quantity").GetInt32());
        Assert.Equal(75, f.Books[b.Id].Protection!.Value[1].GetProperty("quantity").GetInt32());
        Assert.All(await f.Runner.OnDailySignalAsync(signal, default), x => Assert.Equal("Blocked", x.State));
        var keys = await f.Runner.OutstandingAsync(default);
        var first = keys.Single(k => k.AccountId == a.Id);
        var second = keys.Single(k => k.AccountId == b.Id);
        Assert.Equal("Unavailable", (await f.Runner.ReconcileAsync(first with { AccountId = b.Id }, true, default)).State);
        await using (var db = f.CreateDbContext())
            await f.Commands(db).RevokeAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, a.Id, version, default);
        Assert.Equal("ExitPending", (await f.Runner.ReconcileAsync(first, true, default)).State);
        Assert.Equal("Flat", (await f.Runner.ReconcileAsync(first, true, default)).State);
        Assert.Equal(25, f.Books[a.Id].Orders.Single(o => o.Side == "SELL").Units);
        Assert.Equal("deleted", f.Books[a.Id].Trigger);
        var book = f.Books[b.Id];
        Assert.Single(book.Orders);
        book.Trigger = "triggered";
        book.Orders.Add(new("300", "SELL", 75, 0, 84.95m, null, "OPEN"));
        Assert.Equal("TriggeredUnfilled", (await f.Runner.ReconcileAsync(second, true, default)).State);
        book.Orders[1] = book.Orders[1] with { Filled = 75, Status = "COMPLETE" };
        Assert.Equal("Flat", (await f.Runner.ReconcileAsync(second, true, default)).State);
        Assert.Equal(2, book.Orders.Count);
        Assert.Empty(await f.Runner.OutstandingAsync(default));
        await using var read = f.CreateDbContext();
        Assert.Equal(250m, (await read.FindAsync<ExecutionIntent>(first.IntentId))!.GrossInr);
        Assert.Equal(-1128.75m, (await read.FindAsync<ExecutionIntent>(second.IntentId))!.GrossInr);
        Assert.Equal(4, read.Set<ExecutionFill>().Count());
    }

    [Fact]
    public async Task Lost_ack_recovers_by_unique_tag_after_restart_never_by_resubmission()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        await f.Approve(a);
        f.Books[a.Id].Timeout = true;
        var signal = f.NewSignal();
        var first = Assert.Single(await f.Runner.OnDailySignalAsync(signal, default));
        Assert.Equal("ReconciliationRequired", first.State);
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(signal, default)).State);
        Assert.Equal("Protected", (await f.Runner.ReconcileAsync(first.Key!, false, default)).State);
        Assert.Single(f.Books[a.Id].Orders);
        Assert.Single(f.Calls, c => c.Path == "/gtt/triggers" && c.Method == "POST");

        await using var db = f.CreateDbContext();
        var link = (await db.FindAsync<BrokerAccount>(a.Id))!;
        link.ExpiresAt = f.GetUtcNow();
        await db.SaveChangesAsync();
        Assert.Equal("AccountRecoveryRequired", (await f.Runner.ReconcileAsync(first.Key!, true, default)).State);
        link.ExpiresAt = f.GetUtcNow().AddHours(1);
        link.Version = Guid.NewGuid();
        await db.SaveChangesAsync();
        Assert.Equal("Protected", (await f.Runner.ReconcileAsync(first.Key!, false, default)).State);
        Assert.Equal("SessionChanged", Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).State);
        Assert.Single(f.Books[a.Id].Orders);
    }

    [Fact]
    public async Task Revocation_during_preflight_prevents_dispatch_without_disarming_a_sibling()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        var sibling = f.Link();
        var version = await f.Approve(a);
        await f.Approve(sibling);
        f.Books[a.Id].BeforeNet = async () =>
        {
            await using var db = f.CreateDbContext();
            await f.Commands(db).RevokeAsync(f.Caller(), f.Day.PortfolioId, f.Day.SessionDate, a.Id, version, default);
        };
        var outcomes = await f.Runner.OnDailySignalAsync(f.NewSignal(), default);
        Assert.Empty(f.Books[a.Id].Orders);
        Assert.Equal("Blocked", outcomes.Single(x => x.Key?.AccountId == a.Id).State);
        Assert.Equal("Protected", outcomes.Single(x => x.Key?.AccountId == sibling.Id).State);
        Assert.Equal(sibling.Id, Assert.Single(await f.Runner.OutstandingAsync(default)).AccountId);
        Assert.Single(f.Books[sibling.Id].Orders);
    }

    [Fact]
    public async Task Unverified_trigger_or_external_close_cannot_synthesize_an_exit()
    {
        var f = new ExecutionFixture();
        var account = f.Link();
        await f.Approve(account);
        var key = Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).Key!;
        var book = f.Books[account.Id];
        var condition = book.Condition;
        book.Condition = JsonSerializer.SerializeToElement(new
            { exchange = "NFO", tradingsymbol = "NIFTYTEST", trigger_values = new[] { 75, 120 } });
        Assert.Equal("ReconciliationRequired", (await f.Runner.ReconcileAsync(key, true, default)).State);
        Assert.Equal("active", book.Trigger);
        book.Condition = condition;
        book.ReportedNet = 0;
        Assert.Equal("ExternalClosure", (await f.Runner.ReconcileAsync(key, true, default)).State);
        Assert.Single(book.Orders);
        Assert.Equal("deleted", book.Trigger);
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).State);
        Assert.Single(await f.Runner.OutstandingAsync(default));
    }

    [Fact]
    public async Task No_backfill_on_late_approval_rollover_or_rejected_quantity_and_permissions()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        var late = f.NewSignal();
        Assert.Empty(await f.Runner.OnDailySignalAsync(late, default));
        await f.Approve(a);
        Assert.Empty(await f.Runner.OnDailySignalAsync(late, default));
        f.AllowWrites = false;
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).State);
        f.AllowWrites = true;
        f.Funds = 2499;
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).State);
        f.Funds = 50000;
        f.MaxUnits = 24;
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default)).State);
        f.Advance(TimeSpan.FromDays(1));
        Assert.Empty(await f.Runner.OnDailySignalAsync(f.NewSignal(), default));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Rejected_entry_is_not_an_exposure_and_a_missing_GTT_ack_is_never_retried()
    {
        var f = new ExecutionFixture();
        var a = f.Link();
        await f.Approve(a);
        f.Books[a.Id].Fill = 0;
        var rejected = f.NewSignal();
        Assert.Equal("Unfilled", Assert.Single(await f.Runner.OnDailySignalAsync(rejected, default)).State);
        Assert.Equal("Blocked", Assert.Single(await f.Runner.OnDailySignalAsync(rejected, default)).State);
        f.Books[a.Id].Fill = null;
        f.Books[a.Id].TriggerTimeout = true;
        var outcome = Assert.Single(await f.Runner.OnDailySignalAsync(f.NewSignal(), default));
        Assert.Equal("ReconciliationRequired", outcome.State);
        Assert.Equal("ProtectionUnknown", (await f.Runner.ReconcileAsync(outcome.Key!, true, default)).State);
        Assert.Equal(2, f.Books[a.Id].Orders.Count);
        Assert.Single(f.Calls, c => c.Path == "/gtt/triggers");
    }

    [Fact]
    public async Task Sahi_wire_uses_paise_and_all_ack_ids_and_distinguishes_open_partial_from_fills()
    {
        var f = new ExecutionFixture();
        var link = f.Link("sahi");
        var route = new BrokerRoute(f.Day, link.Id, link.Broker, link.BrokerUserId!, link.Version, link.ExpiresAt!.Value);
        var broker = new SahiBroker(new BrokerGateway(f, route, (_, _) => Task.FromResult(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.PlaceAsync("NIFTY",
            new ExecutionOrder { Leg = "Entry", Units = 50, LimitPrice = 100.05m }, default));
        Assert.Empty(f.Calls);
        var order = new ExecutionOrder { Leg = "Exit", Units = 50, LimitPrice = 100.05m };
        Assert.Equal(new[] { "12", "13" }, await broker.PlaceAsync("NIFTY", order, default));
        order.BrokerOrderId = "12";
        var snapshot = await broker.InspectAsync("NIFTY", order, default);
        Assert.False(snapshot.Final);
        Assert.Equal(100.05m, Assert.Single(snapshot.Fills).Price);
        Assert.Equal(25, await broker.NetAsync("NIFTY", default));
        await broker.CancelAsync("12", default);
        Assert.Equal("DELETE", f.Calls.Last().Method);
        await Assert.ThrowsAsync<NotSupportedException>(() => broker.ProtectAsync("NIFTY", new(), default));
    }
}

internal sealed class ExecutionFixture : TimeProvider, IDbContextFactory<ExecutionLedger>, IExecutionPolicy, IExecutionTransport
{
    private readonly DbContextOptions<ExecutionLedger> _options = new DbContextOptionsBuilder<ExecutionLedger>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private DateTimeOffset _now = new(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);
    internal readonly IndiaDay Day = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(2026, 12, 21));
    internal readonly Guid Us = Guid.NewGuid();
    internal readonly Dictionary<Guid, Book> Books = [];
    internal readonly List<(string Method, string Path)> Calls = [];
    internal bool AllowWrites = true;
    internal decimal Funds = 50000;
    internal int MaxUnits = 200;
    internal IndiaExecution Runner => IndiaExecution.WithFixture(this);
    public ExecutionLedger CreateDbContext() => new(_options);
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan amount) => _now += amount;
    internal IndiaSignal NewSignal() => new(Day, Guid.NewGuid(), _now = _now.AddSeconds(1), Day.SessionDate, 25000, "CE", 25);

    public ExecutionFixture()
    {
        using var db = CreateDbContext();
        foreach (var market in new[] { "india", "us" })
            db.Add(new PaperPortfolio
            {
                Id = market == "india" ? Day.PortfolioId : Us, TenantId = Day.TenantId, OwnerId = Day.OwnerId,
                Market = market, Currency = market == "india" ? "INR" : "USD", Name = "Test", Strategy = "intraday_options_scalping"
            });
        db.Add(new PortfolioExchangeSession("india", Day.SessionDate, _now.AddHours(-1), _now.AddHours(5), "fixture", _now));
        db.SaveChanges();
    }

    internal BrokerAccount Link(string broker = "zerodha", Guid? owner = null)
    {
        using var db = CreateDbContext();
        var link = new BrokerAccount
        {
            TenantId = Day.TenantId, OwnerId = owner ?? Day.OwnerId, Label = "Test", Broker = broker,
            BrokerUserId = Guid.NewGuid().ToString("N"), Status = "connected", ProtectedToken = "fixture",
            LoginAt = _now.AddMinutes(-5), ExpiresAt = _now.AddHours(6)
        };
        db.Add(link);
        db.SaveChanges();
        Books.Add(link.Id, new Book());
        return link;
    }

    internal ClaimsPrincipal Caller(Guid? owner = null, Guid? tenant = null, bool app = false) =>
        new(new ClaimsIdentity([new("tid", (tenant ?? Day.TenantId).ToString()), new("oid", (owner ?? Day.OwnerId).ToString()),
            new("scp", "access_as_user"), new("idtyp", app ? "app" : "user")], "delegated"));

    internal IndiaAuthorizations Commands(ExecutionLedger db) => new(db, new AuthOptions { Enabled = true }, this);
    internal async Task<Guid> Approve(BrokerAccount link, int lots = 1, ClaimsPrincipal? caller = null,
        Guid? portfolio = null, Guid? version = null)
    {
        await using var db = CreateDbContext();
        return await Commands(db).ApproveAsync(caller ?? Caller(), portfolio ?? Day.PortfolioId, Day.SessionDate,
            link.Id, new(version ?? link.Version, lots, 2, lots * 3000, 5000, "fixture", _now.AddHours(3)), default);
    }

    public EntryPlan Entry(BrokerRoute route, Authorization approval, IndiaSignal signal) =>
        new(route, signal.Id, "fixture", _now, "NIFTY", "NFO", "NIFTYTEST", "22", signal.Expiry, signal.Strike, signal.Right,
            25, 0.05m, MaxUnits, 100m, 101m, approval.Lots * 2500, Funds, 500, 1500, true, true);
    public OcoPlan Protection(BrokerRoute route, string policyVersion, ExecutionIntent position, int units, decimal average) =>
        new(_now, 100, 85.01m, 84.96m, 120, 119.95m, MidpointRounding.ToNegativeInfinity, MidpointRounding.ToNegativeInfinity);
    public decimal? ExitLimit(BrokerRoute route, string policyVersion, ExecutionIntent position, int units) => 110;
    public Task<BrokerPermission?> VerifyAsync(BrokerRoute route, CancellationToken ct) =>
        Task.FromResult<BrokerPermission?>(new(route, true, AllowWrites, true, true, true, true));

    internal sealed record Order(string Id, string Side, int Units, int Filled, decimal Price, string? Tag, string Status)
    {
        internal object Detail => new { order_id = Id, exchange = "NFO", tradingsymbol = "NIFTYTEST", product = "NRML",
            transaction_type = Side, order_type = "LIMIT", price = Price, quantity = Units, tag = Tag, status = Status,
            filled_quantity = Filled };
        internal object Trade => new { trade_id = "1", order_id = Id, exchange = "NFO", tradingsymbol = "NIFTYTEST",
            transaction_type = Side, product = "NRML", quantity = Filled, average_price = Price, fill_timestamp = "2026-12-21 10:30:01" };
    }

    internal sealed class Book
    {
        internal readonly List<Order> Orders = [];
        internal int? Fill;
        internal int? ReportedNet;
        internal Func<Task>? BeforeNet;
        internal bool Timeout;
        internal bool TriggerTimeout;
        internal bool OpenPartial;
        internal string? Trigger;
        internal JsonElement? Protection;
        internal JsonElement Condition;
    }

    private static HttpResponseMessage Response(object data, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = JsonContent.Create(data) };
    private static HttpResponseMessage Kite(object data) => Response(new { status = "success", data });

    public async Task<HttpResponseMessage> SendAsync(BrokerRoute route, HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.OriginalString;
        var method = request.Method.Method;
        Calls.Add((method, path));
        var book = Books[route.AccountId];
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        if (route.Broker == "sahi") return Sahi(path, method, body);
        var form = QueryHelpers.ParseQuery(body);
        Assert.Equal("3", request.Headers.GetValues("X-Kite-Version").Single());
        if (path == "/portfolio/positions")
        {
            if (book.BeforeNet is not null) await book.BeforeNet();
            var net = book.ReportedNet ?? book.Orders.Sum(o => o.Filled * (o.Side == "BUY" ? 1 : -1));
            return Kite(new { net = new[] { new { exchange = "NFO", tradingsymbol = "NIFTYTEST", product = "NRML", quantity = net } } });
        }
        if (path == "/orders/regular" && method == "POST")
        {
            Assert.Equal("NRML", form["product"].ToString());
            var quantity = int.Parse(form["quantity"].ToString(), CultureInfo.InvariantCulture);
            var side = form["transaction_type"].ToString();
            var filled = side == "BUY" ? book.Fill ?? quantity : quantity;
            var order = new Order((100 + book.Orders.Count).ToString(CultureInfo.InvariantCulture), side, quantity, filled,
                decimal.Parse(form["price"].ToString(), CultureInfo.InvariantCulture), form["tag"],
                filled == 0 ? "REJECTED" : filled == quantity ? "COMPLETE" : book.OpenPartial ? "OPEN" : "CANCELLED");
            book.Orders.Add(order);
            if (book.Timeout) throw new TimeoutException();
            return Kite(new { order_id = order.Id });
        }
        if (path == "/orders") return Kite(book.Orders.Select(o => o.Detail));
        if (method == "DELETE" && path == "/orders/regular/100")
        {
            book.Orders[0] = book.Orders[0] with { Status = "CANCELLED" };
            return Kite(new { order_id = "100" });
        }
        if (path.StartsWith("/orders/", StringComparison.Ordinal))
        {
            var order = book.Orders.Single(o => o.Id == path.Split('/')[2]);
            if (path.EndsWith("/trades", StringComparison.Ordinal))
                return Kite(order.Filled > 0 ? new[] { order.Trade } : Array.Empty<object>());
            return Kite(new[] { order.Detail });
        }
        if (path == "/gtt/triggers" && method == "POST")
        {
            book.Condition = JsonSerializer.Deserialize<JsonElement>(form["condition"].ToString());
            book.Protection = JsonSerializer.Deserialize<JsonElement>(form["orders"].ToString());
            Assert.Equal(book.Protection.Value.GetArrayLength() == 1 ? "single" : "two-leg", form["type"].ToString());
            Assert.Equal(85, book.Condition.GetProperty("trigger_values")[0].GetDecimal());
            book.Trigger = "active";
            if (book.TriggerTimeout) throw new TimeoutException();
            return Kite(new { trigger_id = 77 });
        }
        Assert.Equal("/gtt/triggers/77", path);
        if (method == "DELETE")
        {
            book.Trigger = "deleted";
            return Kite(new { trigger_id = 77 });
        }
        var legs = book.Protection!.Value.Deserialize<Dictionary<string, object?>[]>()!;
        legs[0]["result"] = book.Trigger == "triggered" ? new
            { account_id = route.UserId, order_result = new { status = "success", order_id = "300" } } : null;
        if (legs.Length > 1) legs[1]["result"] = null;
        return Kite(new { id = 77, user_id = route.UserId, type = legs.Length == 1 ? "single" : "two-leg", condition = book.Condition, orders = legs, status = book.Trigger });
    }

    private HttpResponseMessage Sahi(string path, string method, string body)
    {
        if (path == "/v1/orders" && method == "POST")
        {
            var data = JsonSerializer.Deserialize<JsonElement>(body);
            Assert.Equal(10005, data.GetProperty("price").GetInt32());
            Assert.Equal("S", data.GetProperty("txn_type").GetString());
            Assert.False(data.TryGetProperty("trigger_price", out _));
            return Response(new { order_ids = new[] { "12", "13" } }, HttpStatusCode.Created);
        }
        if (path == "/v1/positions")
            return Response(new { positions = new[] { new { exchange_segment = "NFO", symbol = "NIFTY", product = "M", net_qty = 25 } } });
        if (path == "/v1/orders/12/trades")
            return Response(new { trades = new[] { new { order_id = "12", exchange_trade_id = "1", exchange_segment = "NFO",
                symbol = "NIFTY", product = "M", txn_type = "S", qty = 25, price = 10005, traded_at = _now.ToUnixTimeMilliseconds() } } });
        Assert.Equal("/v1/orders/12", path);
        if (method == "DELETE") return new(HttpStatusCode.NoContent);
        return Response(new { order_id = "12", exchange_segment = "NFO", symbol = "NIFTY", product = "M",
            txn_type = "S", qty = 50, price = 10005, order_type = "LMT", status = "OpenPartial", filled_qty = 25 });
    }
}
