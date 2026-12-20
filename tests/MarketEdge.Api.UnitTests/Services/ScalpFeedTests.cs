using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class ScalpFeedTests
{
    private static readonly PortfolioActor Owner = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly DateOnly Day = new(2026, 12, 18);
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1797566400);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    private sealed class Http(Func<HttpRequestMessage, string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(request)) });
        }
    }

    private static ServiceProvider Setup(Func<HttpRequestMessage, string> reply, Sockets? sockets = null)
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<MarketEdgeDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<TimeProvider>(new Clock());
        services.AddSingleton<IConfiguration>(new ConfigurationManager { ["Portfolios:AllowYahooFills"] = "true" });
        services.AddScoped<BrokerSessions>();
        services.AddScalpFeeds();
        services.AddSingleton<IFeedSocketFactory>(sockets ?? new Sockets());
        services.AddHttpClient(nameof(ScalpFeed)).ConfigurePrimaryHttpMessageHandler(() => new Http(reply));
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> ConnectAsync(ServiceProvider services, string broker, bool selected)
    {
        using var scope = services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<BrokerSessions>();
        var view = await sessions.ConfigureAsync(Owner, null, new BrokerSetup(broker, "test", "pk_test", "sahi_sk_test", false), default);
        var row = await sessions.GetAsync(Owner, view.Id, default);
        row.IsDataDefault = selected;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        await sessions.ConnectAsync(row, new VerifiedLogin("abc12345", "fixture", now.AddHours(1)), default);
        return view.Id;
    }

    private static string History(bool sahi, DateTimeOffset start, int count)
    {
        var candles = Enumerable.Range(0, count).Select(i =>
        {
            var time = start.AddMinutes(i);
            if (count > 375)
            {
                var session = i / 375;
                time = start.AddDays(session == 0 ? 0 : session + 2).AddMinutes(i % 375);
            }
            var minute = i % 375;
            return sahi
                ? new object[] { time.ToUnixTimeMilliseconds(), 2500000, 2500500, 2499000, 2500000 + minute, 0 }
                : new object[] { time.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
                    25000, 25005, 24990, 25000 + minute / 100m, 0 };
        });
        return sahi
            ? JsonSerializer.Serialize(new { instrument_id = 10854, size = "1m", has_more = false, candles })
            : JsonSerializer.Serialize(new { status = "success", data = new { candles } });
    }

    [Fact]
    public async Task IndiaPinsDefaultOrExplicitAccountAndNeverMixesOwnerWarmups()
    {
        var requests = 0;
        using var services = Setup(request =>
        {
            var sahi = requests++ < 2;
            Assert.Equal(sahi ? "direct.sahi.com" : "api.kite.trade", request.RequestUri!.Host);
            Assert.Equal(sahi ? "Bearer" : "token", request.Headers.Authorization!.Scheme);
            var previous = requests % 2 == 1;
            if (!previous) Assert.Contains(sahi ? "to=1797566399999" : "09%3A29%3A59", request.RequestUri.Query);
            var start = Now.AddMinutes(-15).AddDays(previous ? -7 : 0);
            if (previous) Assert.Contains(sahi ? $"from={start.ToUnixTimeMilliseconds()}" : "from=2026-12-11", request.RequestUri.Query);
            return History(sahi, start, previous ? 5 * 375 : 14);
        });
        await ConnectAsync(services, "sahi", true);
        var daily = await ConnectAsync(services, "zerodha", false);
        var feed = services.GetRequiredService<IScalpFeed>();
        var replay = await feed.HistoryAsync(Owner, "india", null, Day, Now, default);
        var history = await feed.HistoryAsync(Owner, "india", daily, Day, Now, default);
        Assert.Equal("sahi ***2345", replay.Source);
        Assert.Equal("zerodha", history.Source);
        Assert.Equal(375, history.PriorCloses.Length);
        Assert.Equal(25000.04m, history.PriorCloses[0]);
        Assert.Equal(25003.74m, history.PriorCloses[^1]);
        Assert.Equal(history.PriorCloses, replay.PriorCloses);
        Assert.Equal(history.Minutes, replay.Minutes);
        Assert.Equal(14, history.Minutes.Length);
        await Assert.ThrowsAsync<PortfolioError>(() => feed.HistoryAsync(Owner with { PrincipalId = Guid.NewGuid() },
            "india", daily, Day, Now, default));
        await Assert.ThrowsAsync<PortfolioError>(() => feed.HistoryAsync(Owner with { TenantId = Guid.NewGuid() },
            "india", null, Day, Now, default));
        Assert.Equal(4, requests);
    }

    [Fact]
    public async Task HistoricalOptionLookupUsesExactWeeklyAtmAndTheOwnersPinnedDefault()
    {
        const string master = """
            instrument_token,tradingsymbol,name,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange
            256265,NIFTY 50,NIFTY 50,,0,0,0,EQ,INDICES,NSE
            41,NIFTY26D2225750CE,NIFTY,2026-12-22,25750,0.05,65,CE,NFO-OPT,NFO
            42,NIFTY26D2225750PE,NIFTY,2026-12-22,25750,0.05,65,PE,NFO-OPT,NFO
            43,NIFTY26DEC25800CE,NIFTY,2026-12-29,25800,0.05,65,CE,NFO-OPT,NFO
            """;
        int reads = 0;
        using var services = Setup(request =>
        {
            reads++;
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/instruments") return master;
            Assert.Equal("/instruments/historical/41/minute", uri.AbsolutePath);
            Assert.Contains("2026-12-18", uri.Query);
            return """
                {"status":"success","data":{"candles":[
                  ["2026-12-18T11:31:00+0530",112.5,120,110,117,650],
                  ["2026-12-18T11:57:00+0530",99,100,90,91.25,130]
                ]}}
                """;
        });
        ((Clock)services.GetRequiredService<TimeProvider>()).Time = FeedHours.For("india", Day).Close;
        var id = await ConnectAsync(services, "zerodha", true);
        var db = services.GetRequiredService<MarketEdgeDbContext>();
        var version = (await db.BrokerAccounts.SingleAsync()).Version;
        var feed = Assert.IsAssignableFrom<IHistoricalOptionFeed>(services.GetRequiredService<IScalpFeed>());
        Task<OptionHistory> Read(decimal spot, Guid key) => feed.ReadOptionAsync(Owner, id, key, Day, spot, "CE", default);
        await Assert.ThrowsAsync<PortfolioError>(() => Read(25753.25m, Guid.NewGuid()));
        Assert.Equal(0, reads);
        var result = await Read(25753.25m, version);
        Assert.Equal(25750, result.Contract.Strike);
        Assert.Equal(Day.AddDays(4), result.Contract.Expiry);
        var at = FeedHours.For("india", Day).Open.AddMinutes(136);
        Assert.Equal(112.5m, result.Minutes[at].Open);
        Assert.Equal(91.25m, result.Minutes[at.AddMinutes(26)].Close);
        Assert.Equal(130, result.Minutes[at.AddMinutes(26)].Volume);
        Assert.False(result.Minutes.ContainsKey(at.AddMinutes(27)));
        await Assert.ThrowsAsync<PortfolioError>(() => Read(25775, version));
        await Assert.ThrowsAsync<PortfolioError>(() => feed.ReadOptionAsync(Owner, id, version, Day.AddDays(-7), 25753, "CE", default));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void HistoricalWeeklyExpiryIncludesTodayAndRollsBackForAnExchangeHoliday()
    {
        var config = new ConfigurationManager();
        Assert.Equal(new DateOnly(2026, 12, 22), FeedHours.NiftyExpiry(new(2026, 12, 22), config));
        Assert.Equal(new DateOnly(2026, 11, 23), FeedHours.NiftyExpiry(new(2026, 11, 20), config));
        using var data = JsonDocument.Parse("""
            {"instrument_id":42,"size":"1m","has_more":false,"candles":[[1797566400000,12000,12200,9900,10200,650]]}
            """);
        var feed = new SahiFeed();
        Assert.Throws<InvalidDataException>(() => feed.ParseHistory(data.RootElement, 41));
        var candle = Assert.Single(feed.ParseHistory(data.RootElement, 42));
        Assert.Equal((120m, 102m, 650L), (candle.Open, candle.Close, candle.Volume));
    }

    [Fact]
    public async Task ChangingDefaultDuringRequestInvalidatesResponseBeforeSecondRead()
    {
        Action? change = null;
        var requests = 0;
        using var services = Setup(_ =>
        {
            requests++;
            change!();
            return History(true, Now.AddDays(-1).AddMinutes(-15), 375);
        });
        await ConnectAsync(services, "sahi", true);
        change = () =>
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MarketEdgeDbContext>();
            db.BrokerAccounts.Single().IsDataDefault = false;
            db.SaveChanges();
        };
        var feed = services.GetRequiredService<IScalpFeed>();
        var error = await Assert.ThrowsAsync<PortfolioError>(() => feed.HistoryAsync(Owner, "india", null, Day, Now, default));
        Assert.Equal("broker-session-changed", error.Message);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task UsRequiresPermissionNotAnIndiaAccountAndVerifiesShortSessionAndMinuteCoverage()
    {
        var previous = new DateTimeOffset(2026, 11, 25, 14, 30, 0, TimeSpan.Zero);
        var current = previous.AddDays(2);
        var count = 210;
        var close = 210;
        var duplicate = false;
        var requests = 0;
        using var services = Setup(request =>
        {
            requests++;
            Assert.Null(request.Headers.Authorization);
            Assert.EndsWith("/chart/QQQ", request.RequestUri!.AbsolutePath);
            Assert.Contains("includePrePost=false", request.RequestUri.Query);
            static object Period(DateTimeOffset t, int minutes) =>
                new { start = t.ToUnixTimeSeconds(), end = t.AddMinutes(minutes).ToUnixTimeSeconds() };
            var meta = new
            {
                symbol = "QQQ", dataGranularity = "1m", instrumentType = "ETF", currency = "USD",
                exchangeTimezoneName = "America/New_York", exchangeName = "NGM",
                tradingPeriods = new[] { new[] { Period(previous, 390) }, new[] { Period(current, close) } }
            };
            var timestamp = Enumerable.Range(0, 390).Select(i => previous.AddMinutes(i).ToUnixTimeSeconds())
                .Concat(Enumerable.Range(0, count).Select(i => current.AddMinutes(duplicate && i == 2 ? 1 : i).ToUnixTimeSeconds())).ToArray();
            var values = Enumerable.Repeat(500, timestamp.Length).ToArray();
            var indicators = new { quote = new[] { new { open = values, high = values, low = values, close = values } } };
            return JsonSerializer.Serialize(new { chart = new { result = new[] { new { meta, timestamp, indicators } }, error = (string?)null } });
        });
        var feed = services.GetRequiredService<IScalpFeed>();
        Task<MarketHistory> Read(Guid? id = null) => feed.HistoryAsync(Owner, "us", id, new(2026, 11, 27), Now, default);
        var history = await Read();
        Assert.Equal(current.AddMinutes(210), history.Close);
        Assert.Equal(210, history.Minutes.Length);
        Assert.Equal(78, history.PriorCloses.Length);
        duplicate = true;
        await Assert.ThrowsAsync<PortfolioError>(() => Read());
        duplicate = false;
        count = 209;
        await Assert.ThrowsAsync<PortfolioError>(() => Read());
        count = 210;
        close = 390;
        await Assert.ThrowsAsync<PortfolioError>(() => Read());
        await Assert.ThrowsAsync<PortfolioError>(() => Read(Guid.NewGuid()));
        services.GetRequiredService<IConfiguration>()["Portfolios:AllowYahooFills"] = "false";
        await Assert.ThrowsAsync<PortfolioError>(() => Read());
        Assert.Equal(4, requests);
    }

    [Fact]
    public void HoursUseDstVerifiedCalendarAndExplicitFutureNseSessions()
    {
        Assert.Equal(14, FeedHours.Previous("us", new(2026, 3, 9)).Open.Hour);
        Assert.Equal(13, FeedHours.For("us", new(2026, 3, 9)).Open.Hour);
        Assert.Throws<PortfolioError>(() => FeedHours.For("india", new(2026, 1, 15)));
        Assert.Equal(1, FeedHours.Previous("india", new(2026, 2, 2)).Open.Day);
        Assert.Throws<PortfolioError>(() => FeedHours.For("india", new(2027, 1, 1)));
        var config = new ConfigurationManager { ["Portfolios:Scalping:NseCalendar:2027-01-01"] = "regular" };
        Assert.Equal(1, FeedHours.Previous("india", new(2027, 1, 4), config).Open.Day);
    }

    [Fact]
    public void BookRejectsStaleOrEmptyDepthWithoutSubstitutingNearbyAndRejectsClockDrift()
    {
        var provider = new KiteFeed();
        var book = new QuoteBook(provider, new NiftyContracts(new()
        {
            [41] = new("zerodha", "NIFTY26D1825050CE", "41", Day, 25050, "CE", 65, .05m),
            [42] = new("zerodha", "NIFTY26D1825000CE", "42", Day, 25000, "CE", 65, .05m)
        }));
        book.Subscribe(null, null);
        book.Subscribe(25050, null);
        var quote = new FeedPacket(41, 83, Now, "", 82, 65, 83, 130);
        var spot = new FeedPacket(provider.IndexId, 25050, Now);
        book.Apply(quote with { Id = 42 }, Now, null);
        book.Apply(quote with { ExchangeAt = Now.AddSeconds(-3).AddTicks(-1) }, Now, null);
        Assert.Empty(book.Apply(spot, Now, null)!.Depth);
        book.Apply(quote, Now, null);
        Assert.Single(book.Apply(spot, Now, null)!.Depth);
        book.Apply(quote with { BidUnits = 0 }, Now, null);
        Assert.Empty(book.Apply(spot, Now, null)!.Depth);
        Assert.Throws<PortfolioError>(() => book.Apply(spot, Now.AddSeconds(4), null));
        Assert.Throws<PortfolioError>(() => book.Apply(spot, Now.AddSeconds(-1), null));
    }

    [Fact]
    public async Task SahiResubscribesDropsSnapshotsAndReturnsAtmPairAndExactHeldDepth()
    {
        const string master = """
            id,symbol,company_name,underlying_symbol,exchange,segment,instrument_type,option_type,expiry_date,strike_price,lot_size,tick_size
            10854,,Nifty 50,,NSE,NSE,IDX,,,0,0,0
            40,NIFTY18DEC26C25000,,NIFTY,NSE,NFO,OPTIDX,CE,18-12-2026,25000,65,0.05
            41,NIFTY18DEC26C25050,,NIFTY,NSE,NFO,OPTIDX,CE,18-12-2026,25050,65,0.05
            42,NIFTY18DEC26P25050,,NIFTY,NSE,NFO,OPTIDX,PE,18-12-2026,25050,65,0.05
            43,NIFTY18DEC26P24800,,NIFTY,NSE,NFO,OPTIDX,PE,18-12-2026,24800,65,0.05
            """;
        var held = new OptionContract("sahi", "NIFTY18DEC26P24800", "43", Day, 24800, "PE", 65, .05m);
        const string snapshot = "220c08e6541001180120f0da9801";
        const string levels = "20f44e28808cbabaa8345a0808954e10820118015a0708864e10641801620808fe4e10c3011801620708a64f10641801";
        var first = new Socket([Convert.FromHexString(snapshot), null]);
        var second = new Socket(new[]
        {
            snapshot, "2236082910031805" + levels, "2236082a10031806" + levels, "2236082b10031806" + levels,
            "2236082910031805" + levels, "2236082a10031806" + levels, "2236082b10031806" + levels,
            "220c08e6541001180120e4de9801", "220c08e6541001180120c8df9801"
        }.Select(Convert.FromHexString));
        using var services = Setup(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("assets.sahi.com", request.RequestUri!.Host);
            return master;
        }, new Sockets(first, second));
        var account = await ConnectAsync(services, "sahi", true);
        var feed = services.GetRequiredService<IScalpFeed>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var stream = feed.StreamAsync(Owner, account, Day, () => held, deadline.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(25025, stream.Current.Price);
        Assert.Null(stream.Current.ExchangeAt);
        Assert.Equal(new[] { "41", "42", "43" }, stream.Current.Depth.Select(q => q.Contract.InstrumentId));
        Assert.All(stream.Current.Depth, q =>
        {
            Assert.Equal(100.05m, q.Bid);
            Assert.Equal(130, q.BidUnits);
            Assert.Equal(101.10m, q.Ask);
            Assert.Equal(195, q.AskUnits);
            Assert.Equal(Now, q.ExchangeAt);
        });
        Assert.Equal(Convert.FromHexString("0a0708031203e6542b"), first.Sent[0]);
        Assert.Equal(first.Sent[0], second.Sent[0]);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(25026, stream.Current.Price);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.MoveNextAsync());
    }

    [Fact]
    public async Task KiteContinuousStreamUsesFullExchangeTimestampsAndFencesRevocation()
    {
        var bytes = new byte[222];
        void Int(int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), value);
        bytes[1] = 2;
        bytes[3] = 184;
        Int(4, 41);
        Int(4 + 44, (int)Now.AddMinutes(-10).ToUnixTimeSeconds());
        Int(4 + 60, (int)Now.AddSeconds(-3).ToUnixTimeSeconds());
        Int(4 + 64, 65);
        Int(4 + 68, 8355);
        Int(4 + 124, 130);
        Int(4 + 128, 8400);
        bytes[189] = 32;
        Int(190, 256265);
        Int(194, 2502600);
        Int(190 + 28, (int)Now.ToUnixTimeSeconds());
        var socket = new Socket([[0], bytes, bytes]);
        using var services = Setup(request =>
        {
            Assert.Equal("token", request.Headers.Authorization!.Scheme);
            return """
                instrument_token,tradingsymbol,name,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange
                256265,NIFTY 50,NIFTY 50,,0,0,0,EQ,INDICES,NSE
                41,NIFTY26D1825050CE,NIFTY,2026-12-18,25050,0.05,65,CE,NFO-OPT,NFO
                """;
        }, new Sockets(socket));
        var account = await ConnectAsync(services, "zerodha", true);
        var feed = services.GetRequiredService<IScalpFeed>();
        var held = new OptionContract("zerodha", "NIFTY26D1825050CE", "41", Day, 25050, "CE", 65, .05m);
        await using var stream = feed.StreamAsync(Owner, account, Day, () => held, default).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(Now, stream.Current.ExchangeAt);
        var depth = Assert.Single(stream.Current.Depth);
        Assert.Equal(83.55m, depth.Bid);
        Assert.Equal(84m, depth.Ask);
        Assert.Equal(Now.AddSeconds(-3), depth.ExchangeAt);
        Assert.Contains("\"full\"", Encoding.UTF8.GetString(socket.Sent[1]));
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BrokerSessions>().DisconnectAsync(Owner, account, false, default);
        var error = await Assert.ThrowsAsync<PortfolioError>(async () => await stream.MoveNextAsync());
        Assert.Equal("broker-session-changed", error.Message);
    }

    private sealed class Sockets(params Socket[] connections) : IFeedSocketFactory
    {
        private int next;
        public Task<WebSocket> ConnectAsync(Uri uri, string? bearer, CancellationToken ct)
        {
            Assert.Equal("wss", uri.Scheme);
            Assert.Equal(bearer is null ? "ws.kite.trade" : "direct.sahi.com", uri.Host);
            return Task.FromResult<WebSocket>(connections[next++]);
        }
    }

    private sealed class Socket(IEnumerable<byte[]?> frames) : WebSocket
    {
        private readonly Queue<byte[]?> pending = new(frames);
        public List<byte[]> Sent { get; } = [];
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (pending.Count == 0) await Task.Delay(Timeout.Infinite, ct);
            if (pending.Dequeue() is not { } data) return new(0, WebSocketMessageType.Close, true);
            data.CopyTo(buffer.AsSpan());
            return new(data.Length, WebSocketMessageType.Binary, true);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken ct)
        {
            Sent.Add(buffer.ToArray());
            return Task.CompletedTask;
        }
    }
}
