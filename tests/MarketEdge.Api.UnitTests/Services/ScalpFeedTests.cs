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

    private sealed class Http(Func<HttpRequestMessage, string> reply, Func<HttpRequestMessage, HttpStatusCode>? status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(status?.Invoke(request) ?? HttpStatusCode.OK)
                { Content = new StringContent(reply(request)) });
        }
    }

    private static ServiceProvider Setup(Func<HttpRequestMessage, string> reply, Sockets? sockets = null,
        Func<HttpRequestMessage, HttpStatusCode>? status = null)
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
        services.AddHttpClient(nameof(ScalpFeed)).ConfigurePrimaryHttpMessageHandler(() => new Http(reply, status));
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

    private static string QqqHistory(DateTimeOffset previous, DateTimeOffset current, int close, long[] timestamp)
    {
        static object Period(DateTimeOffset t, int minutes) =>
            new { start = t.ToUnixTimeSeconds(), end = t.AddMinutes(minutes).ToUnixTimeSeconds() };
        var meta = new
        {
            symbol = "QQQ", dataGranularity = "1m", instrumentType = "ETF", currency = "USD",
            exchangeTimezoneName = "America/New_York", exchangeName = "NGM",
            tradingPeriods = new[] { new[] { Period(previous, 390) }, new[] { Period(current, close) } }
        };
        var values = Enumerable.Repeat(500, timestamp.Length).ToArray();
        var indicators = new { quote = new[] { new { open = values, high = values, low = values, close = values } } };
        return JsonSerializer.Serialize(new { chart = new { result = new[] { new { meta, timestamp, indicators } }, error = (string?)null } });
    }

    private static IConfiguration EnableAlpaca(ServiceProvider services, DateTimeOffset now)
    {
        ((Clock)services.GetRequiredService<TimeProvider>()).Time = now;
        var config = services.GetRequiredService<IConfiguration>();
        config["Portfolios:Scalping:Alpaca:Enabled"] = "true";
        config["APCA_API_KEY_ID"] = "fixture-id";
        config["APCA_API_SECRET_KEY"] = "fixture-secret";
        return config;
    }

    private static string AlpacaBars(DateTimeOffset start, int count, string? next = null, string symbol = "QQQ") =>
        JsonSerializer.Serialize(new
        {
            symbol, next_page_token = next,
            bars = Enumerable.Range(0, count).Select(i => new
            {
                t = start.AddMinutes(i).UtcDateTime, o = 610, h = 615, l = 605, c = 610 + i / 100m
            })
        });

    [Fact]
    public async Task AlpacaIsPrimaryAndPagesAFullWarmupWithoutRequestingTheFormingCandle()
    {
        var day = new DateOnly(2026, 3, 9);
        var previous = FeedHours.Previous("us", day);
        var current = FeedHours.For("us", day);
        int calls = 0;
        using var services = Setup(request =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://data.alpaca.markets/v2/stocks/QQQ/bars", uri.GetLeftPart(UriPartial.Path));
            Assert.Equal("fixture-id", request.Headers.GetValues("APCA-API-KEY-ID").Single());
            Assert.Equal("fixture-secret", request.Headers.GetValues("APCA-API-SECRET-KEY").Single());
            Assert.DoesNotContain("fixture", uri.Query);
            Assert.Contains("timeframe=1Min&feed=iex", uri.Query);
            calls++;
            if (calls <= 2)
            {
                Assert.Contains("start=2026-03-06T14:30:00Z", uri.Query);
                Assert.Contains("end=2026-03-06T20:59:59Z", uri.Query);
                if (calls == 1) return AlpacaBars(previous.Open, 200, "part+/2=");
                Assert.Contains("page_token=part%2B%2F2%3D", uri.Query);
                return AlpacaBars(previous.Open.AddMinutes(200), 190);
            }
            Assert.Contains("start=2026-03-09T13:30:00Z", uri.Query);
            Assert.Contains("end=2026-03-09T13:31:59Z", uri.Query);
            return AlpacaBars(current.Open, 2);
        });
        var config = EnableAlpaca(services, current.Open.AddMinutes(2).AddSeconds(55));
        var feed = services.GetRequiredService<IScalpFeed>();
        var history = await feed.HistoryAsync(Owner, "us", null, day, current.Close, default);
        Assert.Equal("Alpaca (iex)", history.Source);
        Assert.Equal(78, history.PriorCloses.Length);
        Assert.Equal(611.89m, history.PriorCloses[^1]);
        Assert.Equal(2, history.Minutes.Length);
        Assert.Equal(current.Open.AddMinutes(1), history.Minutes[^1].Start);
        config["Portfolios:AllowYahooFills"] = "false";
        var again = await feed.HistoryAsync(Owner, "us", null, day, current.Close, default);
        Assert.Equal(history.Minutes, again.Minutes);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("forbidden")]
    [InlineData("incomplete")]
    [InlineData("duplicate")]
    [InlineData("wrong-symbol")]
    [InlineData("invalid-price")]
    [InlineData("invalid-json")]
    public async Task YahooFallbackRevalidatesBothWindowsAndNeverReceivesAlpacaHeaders(string problem)
    {
        var day = new DateOnly(2026, 11, 27);
        var current = FeedHours.For("us", day);
        var previous = FeedHours.Previous("us", day);
        int alpaca = 0, yahoo = 0;
        using var services = Setup(request =>
        {
            if (request.RequestUri!.Host == "data.alpaca.markets")
            {
                alpaca++;
                Assert.Contains("feed=sip", request.RequestUri.Query);
                if (problem == "forbidden") return "private-provider-message";
                if (alpaca == 1) return AlpacaBars(previous.Open, 390);
                Assert.Contains("end=2026-11-27T17:59:59Z", request.RequestUri.Query);
                return problem switch
                {
                    "incomplete" => AlpacaBars(current.Open, 209),
                    "duplicate" => AlpacaBars(current.Open, 210).Replace("14:31:00Z", "14:30:00Z"),
                    "wrong-symbol" => AlpacaBars(current.Open, 210, symbol: "SPY"),
                    "invalid-price" => AlpacaBars(current.Open, 210).Replace("\"l\":605", "\"l\":620"),
                    "invalid-json" => "{private-provider-message",
                    _ => throw new InvalidOperationException()
                };
            }
            yahoo++;
            Assert.Equal("query1.finance.yahoo.com", request.RequestUri.Host);
            Assert.False(request.Headers.Contains("APCA-API-KEY-ID"));
            Assert.False(request.Headers.Contains("APCA-API-SECRET-KEY"));
            var times = Enumerable.Range(0, 390).Select(i => previous.Open.AddMinutes(i).ToUnixTimeSeconds())
                .Concat(Enumerable.Range(0, 210).Select(i => current.Open.AddMinutes(i).ToUnixTimeSeconds()));
            return QqqHistory(previous.Open, current.Open, 210, [.. times]);
        }, status: request => problem == "forbidden" && request.RequestUri!.Host == "data.alpaca.markets"
            ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        var config = EnableAlpaca(services, current.Close);
        config["Portfolios:Scalping:Alpaca:Feed"] = "sip";
        if (problem == "missing") config["APCA_API_SECRET_KEY"] = null;
        var history = await services.GetRequiredService<IScalpFeed>().HistoryAsync(Owner, "us", null, day, current.Close, default);
        Assert.StartsWith("Yahoo fallback", history.Source);
        Assert.DoesNotContain("private-provider-message", history.Source);
        Assert.DoesNotContain("fixture", history.Source);
        Assert.Equal(problem == "missing" ? 0 : problem == "forbidden" ? 1 : 2, alpaca);
        Assert.Equal(1, yahoo);
        Assert.Equal(210, history.Minutes.Length);
        Assert.All(history.PriorCloses, close => Assert.Equal(500m, close));
    }

    [Fact]
    public async Task QqqExhaustedFeedsFailClosedAndCancellationDoesNotStartFallback()
    {
        using var canceled = new CancellationTokenSource();
        var calls = 0;
        using var services = Setup(_ =>
        {
            if (++calls == 4)
            {
                canceled.Cancel();
                canceled.Token.ThrowIfCancellationRequested();
            }
            throw new HttpRequestException("private-provider-message");
        });
        var hours = FeedHours.For("us", Day);
        var config = EnableAlpaca(services, hours.Close);
        var feed = services.GetRequiredService<IScalpFeed>();
        Task<MarketHistory> Read() => feed.HistoryAsync(Owner, "us", null, Day, hours.Close, canceled.Token);
        config["Portfolios:AllowYahooFills"] = "false";
        var disabled = await Assert.ThrowsAsync<PortfolioError>(Read);
        Assert.Contains("fallback disabled", disabled.Message);
        Assert.Equal(1, calls);
        config["Portfolios:AllowYahooFills"] = "true";
        var unavailable = await Assert.ThrowsAsync<PortfolioError>(Read);
        Assert.Contains("Alpaca", unavailable.Message);
        Assert.Contains("Yahoo", unavailable.Message);
        Assert.DoesNotContain("private-provider-message", unavailable.Message);
        Assert.Equal(3, calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData(390)]
    [InlineData(181)]
    public async Task QqqIgnoresYahooSnapshotsOutsideCompletedMinutesButStillRequiresTheWarmup(int completed)
    {
        var current = FeedHours.For("us", Day);
        var previous = FeedHours.Previous("us", Day);
        var end = current.Open.AddMinutes(completed);
        var timestamps = Enumerable.Range(0, 391).Select(i => previous.Open.AddMinutes(i).ToUnixTimeSeconds())
            .Concat(Enumerable.Range(0, completed + 1).Select(i => current.Open.AddMinutes(i).ToUnixTimeSeconds()))
            .Append(current.Close.AddDays(3).ToUnixTimeSeconds()).ToList();
        using var services = Setup(_ => QqqHistory(previous.Open, current.Open, 390, [.. timestamps]));
        ((Clock)services.GetRequiredService<TimeProvider>()).Time = current.Close.AddDays(3);
        var feed = services.GetRequiredService<IScalpFeed>();
        Task<MarketHistory> Read() => feed.HistoryAsync(Owner, "us", null, Day, end, default);

        var history = await Read();
        Assert.Equal(78, history.PriorCloses.Length);
        Assert.Equal(completed, history.Minutes.Length);
        Assert.Equal(end.AddMinutes(-1), history.Minutes[^1].Start);
        timestamps.Remove(previous.Close.AddMinutes(-1).ToUnixTimeSeconds());
        await Assert.ThrowsAsync<PortfolioError>(() => Read());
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
            var timestamp = Enumerable.Range(0, 390).Select(i => previous.AddMinutes(i).ToUnixTimeSeconds())
                .Concat(Enumerable.Range(0, count).Select(i => current.AddMinutes(duplicate && i == 2 ? 1 : i).ToUnixTimeSeconds()))
                .Append(current.AddMinutes(210).ToUnixTimeSeconds()).ToArray();
            return QqqHistory(previous, current, close, timestamp);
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
    public async Task KiteReconnectsAfterSilenceAndReturnsTheFirstFreshTickAfterTheGap()
    {
        static byte[] Index(DateTimeOffset at)
        {
            var bytes = new byte[36];
            bytes[1] = 1;
            bytes[3] = 32;
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), 256265);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), 2502600);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(32), (int)at.ToUnixTimeSeconds());
            return bytes;
        }
        var later = Now.AddSeconds(5);
        var first = new Socket([Index(Now)]);
        var second = new Socket([Index(later)]);
        using var services = Setup(_ => """
            instrument_token,tradingsymbol,name,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange
            256265,NIFTY 50,NIFTY 50,,0,0,0,EQ,INDICES,NSE
            41,NIFTY26D1825050CE,NIFTY,2026-12-18,25050,0.05,65,CE,NFO-OPT,NFO
            """, new Sockets(first, second));
        var account = await ConnectAsync(services, "zerodha", true);
        var feed = services.GetRequiredService<IScalpFeed>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = feed.StreamAsync(Owner, account, Day, () => null, deadline.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(Now, stream.Current.ReceivedAt);
        ((Clock)services.GetRequiredService<TimeProvider>()).Time = later;
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(later, stream.Current.ReceivedAt);
        Assert.Equal(first.Sent[0], second.Sent[0]);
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
