using System.Net;
using System.Text.Json;
using FluentAssertions;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class OptionChainTests
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T11:03:00+05:30");
    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    internal static readonly OptionsSettings Settings = new()
    {
        KiteApiKey = "synthetic-key", KiteApiSecret = "fixture",
        KiteRedirectUrl = "https://example.test/api/india/options/connection/callback",
        TokenEncryptionKey = Convert.ToBase64String(new byte[32])
    };
    private static readonly OptionsTokenCipher Cipher = new(Settings);

    internal sealed class Fixture(string indexCode) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool MissingOptions { get; set; }
        public bool MissingIntraday { get; set; }
        public bool MissingDaily { get; set; }
        public bool McxDenied { get; set; }
        public bool NoMcxMaster { get; set; }
        public bool Derivatives { get; init; }
        public object[][]? Daily { get; init; }
        public object[][]? Intraday { get; init; }
        public object[][]? Future5 { get; init; }
        public bool FailRequote { get; init; }
        public object? Vix { get; set; } = new { instrument_token = 101, last_price = 15.75m, timestamp = "2026-12-16 11:02:57",
            ohlc = new { open = 15.1m, high = 16, low = 14.9m, close = 15 } };
        public object? Oil { get; set; } = new { instrument_token = 202, last_price = 6272, timestamp = "2026-12-16 11:02:56",
            ohlc = new { open = 6390, high = 6400, low = 6200, close = 6400 } };
        public string Timestamp { get; set; } = "2026-12-16 11:02:59";
        public Action? DuringRead { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            uri.Host.Should().Be("api.kite.trade");
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization!.ToString().Should().Be("token synthetic-key:synthetic-access");
            Requests.Add(uri.PathAndQuery);
            var (market, name, key) = indexCode == "NIFTY50"
                ? ("NFO", "NIFTY", "NSE:NIFTY 50") : ("BFO", "SENSEX", "BSE:SENSEX");
            var contracts = new[]
            {
                (1, "PE", 24900, 100L), (2, "PE", 24800, 300L), (3, "PE", 25100, 900L),
                (4, "CE", 25200, 150L), (5, "CE", 25300, 400L), (6, "CE", 24900, 800L),
                (7, "CE", 25000, 700L), (8, "PE", 25000, 700L)
            };
            static Task<HttpResponseMessage> Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
                Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
            static Task<HttpResponseMessage> Data(object data) => Reply(JsonSerializer.Serialize(new { status = "success", data }));
            if (uri.AbsolutePath == "/instruments/MCX")
            {
                if (NoMcxMaster) return Reply("unavailable", HttpStatusCode.ServiceUnavailable);
                return Reply("""
                    instrument_token,tradingsymbol,name,expiry,strike,instrument_type,exchange
                    201,CRUDEOIL26DECFUT,CRUDEOIL,2026-12-16,0,FUT,MCX
                    203,CRUDEOIL27FEBFUT,CRUDEOIL,2027-02-18,0,FUT,MCX
                    204,CRUDEOILM27JANFUT,CRUDEOILM,2027-01-14,0,FUT,MCX
                    205,CRUDEOIL27JAN6500CE,CRUDEOIL,2027-01-12,6500,CE,MCX
                    202,CRUDEOIL27JANFUT,"CRUDEOIL",2027-01-18,0,FUT,MCX
                    """);
            }
            if (uri.AbsolutePath == $"/instruments/{market}")
            {
                if (MissingOptions) return Reply("no master", HttpStatusCode.ServiceUnavailable);
                var sizing = Derivatives ? ",75,0.05" : "";
                var master = "instrument_token,tradingsymbol,name,expiry,strike,instrument_type,exchange" +
                    (Derivatives ? ",lot_size,tick_size\n" : "\n") +
                    string.Join("\n", contracts.Select(x =>
                        $"{x.Item1},{name}26DEC{x.Item3}{x.Item2},\"{name}\",2026-12-29,{x.Item3},{x.Item2},{market}{sizing}"));
                if (Derivatives) master += "\n" + $"""
                    41,{name}26D2225000CE,{name},2026-12-22,25000,CE,{market},75,0.05
                    42,{name}26D2225000PE,{name},2026-12-22,25000,PE,{market},75,0.05
                    43,{name}26DECFUT,{name},2026-12-29,0,FUT,{market},75,0.05
                    44,{name}26D2225500CE,{name},2026-12-22,25100,CE,{market},75,0.05
                    45,{name}26D2225500PE,{name},2026-12-22,25500,PE,MCX,75,0.05
                    46,OTHER26DECFUT,{name},2026-12-29,0,FUT,{market},75,0.05
                    47,{name}26D2125000PE,OTHER,2026-12-21,25000,PE,{market},75,0.05
                    """;
                return Reply(master);
            }
            if (uri.AbsolutePath == "/quote")
            {
                var quotes = new Dictionary<string, object>();
                var final = uri.Query.Contains("DECFUT") && uri.Query.Contains(Uri.EscapeDataString(key));
                if (final && FailRequote) return Reply("failed joint quote", HttpStatusCode.ServiceUnavailable);
                if (uri.Query.Contains(Uri.EscapeDataString(key)))
                    quotes[key] = new { instrument_token = 123, last_price = final ? 25001 : 25000, timestamp = Timestamp };
                if (uri.Query.Contains(Uri.EscapeDataString("NSE:INDIA VIX")) && Vix != null)
                    quotes["NSE:INDIA VIX"] = Vix;
                if (uri.Query.Contains(Uri.EscapeDataString("MCX:CRUDEOIL27JANFUT")))
                {
                    if (McxDenied) return Reply("""{"error_type":"PermissionException"}""", HttpStatusCode.Forbidden);
                    if (Oil != null) quotes["MCX:CRUDEOIL27JANFUT"] = Oil;
                }
                foreach (var (id, side, strike, quantity) in contracts)
                {
                    var symbol = $"{market}:{name}26DEC{strike}{side}";
                    if (uri.Query.Contains(Uri.EscapeDataString(symbol)))
                        quotes[symbol] = Derivatives ? Book(id, quantity, 200) :
                            new { instrument_token = id, timestamp = Timestamp, oi = quantity };
                }
                object Book(int id, long oi, decimal last) => new
                {
                    instrument_token = id, oi, last_price = last, volume = 500,
                    timestamp = final && id == 8 ? "2026-12-16 11:02:50" : Timestamp,
                    last_trade_time = "2026-12-16T05:32:58Z",
                    depth = new
                    {
                        buy = new[] { new { price = last - 0.1m, quantity = 225 } },
                        sell = new[] { new { price = last + 0.1m, quantity = 150 } }
                    }
                };
                if (Derivatives)
                {
                    foreach (var (id, suffix) in new[] { (41, "D2225000CE"), (42, "D2225000PE"), (43, "DECFUT") })
                    {
                        var symbol = $"{market}:{name}26{suffix}";
                        if (uri.Query.Contains(Uri.EscapeDataString(symbol)))
                            quotes[symbol] = Book(id, 400, id == 43 ? 25080 : final ? 120 : 110);
                    }
                }
                return Data(quotes);
            }
            if (Derivatives && uri.AbsolutePath == "/instruments/historical/43/5minute" && Future5 != null)
                return Data(new { candles = Future5 });
            if (Derivatives && uri.AbsolutePath is "/instruments/historical/43/5minute" or "/instruments/historical/43/15minute")
                return Data(new { candles = new object[][] {
                    ["2026-12-16T05:15:00Z", 25060, 25090, 25050, 25080, 100],
                    ["2026-12-16T11:00:00+0530", 25080, 25100, 25050, 25070, 100]
                } });
            if (uri.AbsolutePath == "/instruments/historical/123/day")
            {
                if (MissingDaily) return Reply("no history", HttpStatusCode.ServiceUnavailable);
                if (Daily != null) return Data(new { candles = Daily });
                return Data(new { candles = new object[][] {
                    ["2026-12-07T00:00:00+0530", 25000, 25500, 24500, 25000, 0],
                    ["2026-12-11T00:00:00+0530", 25000, 25400, 24600, 25000, 0],
                    ["2026-12-15T00:00:00+0530", 25000, 25100, 24900, 25000, 0],
                    ["2026-12-16T00:00:00+0530", 25000, 25001, 24999, 25000, 0]
                } });
            }
            if (uri.AbsolutePath == "/instruments/historical/123/5minute")
            {
                DuringRead?.Invoke();
                if (MissingIntraday) return Reply("no 5m data", HttpStatusCode.Forbidden);
                if (Intraday != null) return Data(new { candles = Intraday });
                return Data(new { candles = new object[][] {
                    ["2026-12-16T10:55:00+0530", 25000, 25010, 24990, 25000, 0],
                    ["2026-12-16T11:00:00+0530", 25000, 25001, 24999, 25000, 0]
                } });
            }
            throw new Exception($"Unexpected Kite request: {uri.AbsolutePath}");
        }
    }

    internal static async Task<MarketEdgeDbContext> Prepare(string code = "NIFTY50")
    {
        var db = DbContextFactory.Create();
        db.OptionsIndices.Add(new() { Code = code, DerivativeExchange = code == "SENSEX" ? "BFO" : "NFO",
            SpotSymbol = code == "SENSEX" ? "BSE:SENSEX" : "NSE:NIFTY 50" });
        db.OptionsConnections.Add(new()
        {
            UserKey = "alice", BrokerUserId = "broker", Status = "connected", LoginAt = Now.UtcDateTime.AddHours(-1),
            UpdatedAt = Now.UtcDateTime.AddHours(-1), ExpiresAt = Now.UtcDateTime.AddHours(18),
            EncryptedToken = Cipher.Encrypt("alice", "synthetic-access")
        });
        db.OptionsSessions.Add(new() { IndexCode = code, SessionDate = new(2026, 12, 16), IsTradingDay = true,
            OpenTime = new(9, 15), CloseTime = new(15, 30) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }

    internal static async Task AddExpirySessions(MarketEdgeDbContext db, string code)
    {
        for (var day = 17; day <= 29; day++)
        {
            var date = new DateOnly(2026, 12, day);
            db.OptionsSessions.Add(new()
            {
                IndexCode = code, SessionDate = date, Exchange = code == "SENSEX" ? "BSE" : "NSE",
                IsTradingDay = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                OpenTime = new(9, 15), CloseTime = new(15, 30)
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData("NIFTY50", "NFO:NIFTY", "W1")]
    [InlineData("SENSEX", "BFO:SENSEX", "W1")]
    [InlineData("NIFTY50", "NFO:NIFTY", null)]
    public async Task CaptureUsesFinalBooksAndOnlySelectedSlotGetsCoveringFutureBars(string code, string prefix, string? slot)
    {
        using var db = await Prepare(code);
        await AddExpirySessions(db, code);
        var handler = new Fixture(code) { Derivatives = true };
        using var http = new HttpClient(handler);
        var capture = (await new OptionChainService(db, Settings, Cipher, http, new Clock(Now))
            .CaptureAsync("alice", code, slot, default))!;
        capture.Levels.Spot.Should().Be(25001);
        capture.Levels.Expiries.Should().HaveCount(2);
        capture.Slots[0].Expiry.Should().Be(new DateOnly(2026, 12, 22));
        capture.Slots[1].Overlap.Should().Be("M1");
        capture.Cutoff.Should().Be(Now);
        capture.Daily.First().Open.Should().Be(25000);
        capture.Intraday.Single().At.Offset.Should().Be(KiteRead.Ist);
        var call = capture.Books.Single(b => b.Symbol == prefix + "26D2225000CE");
        call.Kind.Should().Be("CE");
        call.LastTradeAt.Should().Be(Now.AddSeconds(-2));
        call.LotSize.Should().Be(75);
        call.TickSize.Should().Be(0.05m);
        call.OpenInterest.Should().Be(400);
        call.Bid.Should().Be(119.9m);
        call.Ask.Should().Be(120.1m);
        call.BidSize.Should().Be(225);
        call.AskSize.Should().Be(150);
        capture.Books.Should().NotContain(b => b.Symbol == prefix + "26DEC25000PE", "its final quote was out of sync");
        capture.Books.Single(b => b.Kind == "FUT").Symbol.Should().Be(prefix + "26DECFUT");
        handler.Requests.Should().NotContain(r => r.Contains("OTHER") || r.Contains("25500") || r.Contains("D2125000"));
        handler.Requests.Should().ContainSingle(r => r.Contains("DECFUT") && r.Contains("D2225000CE")
            && (r.Contains("NSE%3A") || r.Contains("BSE%3A")));
        handler.Requests.Should().Contain(r => r.Contains("/123/5minute?from=2026-11-01"));
        if (slot != null)
        {
            capture.StopFuture.Should().Be(prefix + "26DECFUT");
            capture.Future5.Single().Open.Should().Be(25060);
            capture.Future15.Single().At.Offset.Should().Be(KiteRead.Ist);
            capture.Future15.Single().At.Hour.Should().Be(10);
        }
        else
        {
            capture.StopFuture.Should().BeNull();
            handler.Requests.Should().NotContain(r => r.Contains("historical/43/"));
        }
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task FailedJointQuotePreservesOiButCannotReuseEarlierDepthOrTriggerBars()
    {
        using var db = await Prepare();
        await AddExpirySessions(db, "NIFTY50");
        var handler = new Fixture("NIFTY50") { Derivatives = true, FailRequote = true };
        using var http = new HttpClient(handler);
        var inputs = (await new OptionChainService(db, Settings, Cipher, http, new Clock(Now))
            .CaptureAsync("alice", "NIFTY50", "M1", default))!;
        inputs.Books.Should().BeEmpty();
        inputs.StopFuture.Should().BeNull();
        inputs.Levels.Expiries.Last().HighestCallOi.Should().Be(new OiPeak(24900, 800));
        inputs.Levels.Warnings.Should().Contain(w => w.Contains("Final derivatives quote failed"));
        handler.Requests.Should().NotContain(r => r.Contains("historical/43/"));
    }

    [Fact]
    public async Task CaptureCannotFinishAcrossExchangeClose()
    {
        using var db = await Prepare();
        var clock = new Clock(Now);
        using var http = new HttpClient(new Fixture("NIFTY50") { DuringRead = () => clock.Current = Now.AddHours(5) });
        var service = new OptionChainService(db, Settings, Cipher, http, clock);
        await FluentActions.Awaiting(() => service.CaptureAsync("alice", "NIFTY50", "M1", default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*session changed*");
    }

    [Fact]
    public async Task MissingCalendarKeepsFreshLevelsButNeverInventsDatedTargets()
    {
        using var db = await Prepare();
        db.OptionsSessions.RemoveRange(db.OptionsSessions);
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Fixture("NIFTY50"));
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        var inputs = (await service.CaptureAsync("alice", "NIFTY50", "M1", default))!;
        inputs.DayTarget.Should().BeNull();
        inputs.Slots.Should().HaveCount(5).And.OnlyContain(s => s.TargetAt == null && s.UnavailableReason != null);
        inputs.Levels.Expiries.Single().Support.Should().Be(24800);
        inputs.Levels.Charts[1].BarCount.Should().Be(3);
        inputs.Levels.Warnings.Should().Contain(w => w.Contains("Exchange hours unavailable"));
    }

    [Theory]
    [InlineData("NIFTY50")]
    [InlineData("SENSEX")]
    public async Task RefreshReturnsIndependentLevelsFromCompletedCandlesAndOiWithoutSaving(string code)
    {
        using var db = await Prepare(code);
        var handler = new Fixture(code);
        using var http = new HttpClient(handler);
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        var result = await service.RefreshAsync("alice", code, default);
        var levels = result.Levels!;
        levels.Charts.Select(x => (x.Timeframe, x.Support, x.Resistance)).Should().Equal(
            ("5m", 24990m, 25010m), ("1D", 24900m, 25100m), ("1W", 24500m, 25500m));
        levels.Charts.Select(x => x.BarCount).Should().Equal(1, 3, 1);
        var expiry = levels.Expiries.Single();
        expiry.Support.Should().Be(24800, "OI needs no chart confirmation");
        expiry.Resistance.Should().Be(25300);
        expiry.HighestCallOi.Should().Be(new OiPeak(24900, 800));
        expiry.HighestPutOi.Should().Be(new OiPeak(25100, 900));
        var vix = levels.IndiaVix!;
        vix.Instrument.Should().Be("NSE:INDIA VIX");
        vix.LastPrice.Should().Be(15.75m);
        vix.ChangePct.Should().Be(5);
        vix.Low.Should().Be(14.9m);
        vix.High.Should().Be(16);
        vix.Expiry.Should().BeNull();
        vix.Delayed.Should().BeFalse();
        var crude = levels.CrudeOil!;
        crude.Instrument.Should().Be("MCX:CRUDEOIL27JANFUT");
        crude.Expiry.Should().Be(new DateOnly(2027, 1, 18));
        crude.ChangePct.Should().Be(-2);
        crude.PreviousClose.Should().Be(6400);
        crude.Open.Should().Be(6390);
        handler.Requests.Should().HaveCount(6);
        handler.Requests.Where(x => x.Contains("MCX%3A")).Should().ContainSingle()
            .Which.Should().Contain("NSE%3AINDIA%20VIX").And.Contain("MCX%3ACRUDEOIL27JANFUT");
        db.ChangeTracker.Entries().Should().BeEmpty();
        db.OptionChainSnapshots.Count().Should().Be(0);
        db.OptionsInstruments.Count().Should().Be(0);
        db.OptionsQuotes.Count().Should().Be(0);
        db.JobRuns.Count().Should().Be(0);
        JsonSerializer.Serialize(levels).Should().NotContain("synthetic-access").And.NotContain("candles");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task MissingSourceDoesNotSuppressOtherGroups(bool options, bool intraday, bool daily)
    {
        using var db = await Prepare();
        using var http = new HttpClient(new Fixture("NIFTY50")
            { MissingOptions = options, MissingIntraday = intraday, MissingDaily = daily });
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        var levels = (await service.RefreshAsync("alice", "NIFTY50", default)).Levels!;
        levels.Expiries.Any().Should().Be(!options);
        levels.Charts[0].Support.HasValue.Should().Be(!intraday);
        levels.Charts[1].Support.HasValue.Should().Be(!daily);
        levels.Charts[2].Support.HasValue.Should().Be(!daily);
        levels.Warnings.Should().Contain(x => x.Contains("could not be fetched") || x.Contains("request failed"));
    }

    [Fact]
    public async Task InvalidInputTimesOrWrongFutureTokensDoNotLeakIntoLevels()
    {
        using var db = await Prepare();
        var handler = new Fixture("NIFTY50")
        {
            Vix = new { instrument_token = 101, timestamp = "2026-12-16 11:03:01", last_price = 18 },
            Oil = new { instrument_token = 203, timestamp = "2026-12-16 11:02:00", last_price = 100 }
        };
        using var http = new HttpClient(handler);
        var levels = (await new OptionChainService(db, Settings, Cipher, http, new Clock(Now))
            .RefreshAsync("alice", "NIFTY50", default)).Levels!;
        levels.IndiaVix.Should().BeNull();
        levels.CrudeOil.Should().BeNull();
        levels.Warnings.Should().Contain(x => x.Contains("India VIX")).And.Contain(x => x.Contains("MCX CRUDEOIL"));
        levels.Spot.Should().Be(25000);
        levels.Charts.Should().HaveCount(3);
        levels.Expiries.Single().Support.Should().Be(24800);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingMcxListingsOrQuotePermissionDoNotBlockVixAndOtherInputs(bool missingMaster)
    {
        using var db = await Prepare();
        var handler = new Fixture("NIFTY50") { NoMcxMaster = missingMaster, McxDenied = !missingMaster };
        using var http = new HttpClient(handler);
        var levels = (await new OptionChainService(db, Settings, Cipher, http, new Clock(Now))
            .RefreshAsync("alice", "NIFTY50", default)).Levels!;
        levels.IndiaVix!.ChangePct.Should().Be(5);
        levels.CrudeOil.Should().BeNull();
        levels.Warnings.Should().Contain(x => x.Contains("MCX"));
        levels.Expiries.Single().Resistance.Should().Be(25300);
        levels.Charts[0].Support.Should().Be(24990);
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task UnusablePreviousCloseAndRangeAreNotFabricated_AndStaleInputsAreOmitted()
    {
        using var db = await Prepare();
        using var http = new HttpClient(new Fixture("NIFTY50")
        {
            Vix = new { instrument_token = 101, last_price = 17, timestamp = "2026-12-08 15:30:00" },
            Oil = new { instrument_token = 202, last_price = 6250, timestamp = "2026-12-16 11:02:56",
                ohlc = new { open = 6210, high = 6100, low = 6400, close = 0 } }
        });
        var levels = (await new OptionChainService(db, Settings, Cipher, http, new Clock(Now))
            .RefreshAsync("alice", "NIFTY50", default)).Levels!;
        levels.IndiaVix.Should().BeNull();
        levels.CrudeOil!.LastPrice.Should().Be(6250);
        levels.CrudeOil.PreviousClose.Should().BeNull();
        levels.CrudeOil.ChangePct.Should().BeNull();
        levels.CrudeOil.Low.Should().BeNull();
        levels.CrudeOil.High.Should().BeNull();
        levels.Warnings.Should().Contain(x => x.Contains("inconsistent"));
    }

    [Fact]
    public async Task NoLoginOrWrongOwnerCannotFetchOrReadAnOldResult()
    {
        using var db = await Prepare();
        var handler = new Fixture("NIFTY50");
        using var http = new HttpClient(handler);
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        (await service.RefreshAsync("bob", "NIFTY50", default)).Status.Should().Be("disconnected");
        (await service.CaptureAsync("bob", "NIFTY50", "W1", default)).Should().BeNull();
        await FluentActions.Awaiting(() => service.CaptureAsync("alice", "NIFTY50", "M4", default))
            .Should().ThrowAsync<ArgumentException>();
        var alice = db.OptionsConnections.Single();
        alice.ExpiresAt = Now.UtcDateTime;
        await db.SaveChangesAsync();
        (await service.RefreshAsync("alice", "NIFTY50", default)).Levels.Should().BeNull();
        handler.Requests.Should().BeEmpty();
        await FluentActions.Awaiting(() => service.RefreshAsync("alice", "OTHER", default))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ReLoginDuringRefreshDiscardsAllResults()
    {
        using var db = await Prepare();
        var handler = new Fixture("NIFTY50") { DuringRead = () =>
        {
            db.OptionsConnections.Single().LoginAt = Now.UtcDateTime;
            db.SaveChanges();
        }};
        using var http = new HttpClient(handler);
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        (await service.RefreshAsync("alice", "NIFTY50", default)).Status.Should().Be("disconnected");
    }

    [Fact]
    public async Task OvernightAnalysisUsesOnlyTheVerifiedLastSessionDailyCloseWhenSpotIsRetimestamped()
    {
        using var db = await Prepare();
        await AddExpirySessions(db, "NIFTY50");
        var midnight = DateTimeOffset.Parse("2026-12-17T00:50:00+05:30");
        var handler = new Fixture("NIFTY50")
        {
            Derivatives = true, Timestamp = "2026-12-17 00:15:00",
            Daily = [
                ["2026-12-16T00:00:00+0530", 24900, 25300, 24800, 25123, 0],
                ["2026-12-17T00:00:00+0530", 26000, 26200, 25800, 26123, 0]
            ]
        };
        using var http = new HttpClient(handler);
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(midnight));
        var input = (await service.CaptureAsync("alice", "NIFTY50", "W1", default))!;
        input.Levels.Basis.Should().Be("last-session");
        input.Levels.FromDailyClose.Should().BeTrue();
        input.Levels.Spot.Should().Be(25123);
        input.Levels.SpotObservedAt.Should().Be(DateTimeOffset.Parse("2026-12-16T15:30:00+05:30"));
        input.DayTarget.Should().Be(DateTimeOffset.Parse("2026-12-17T15:30:00+05:30"));
        input.Levels.Warnings.Should().Contain(x => x.Contains("daily close"));
        input.Books.Should().BeEmpty();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-12-16 17:20:00", true)]
    [InlineData("2026-12-16 12:10:00", false)]
    [InlineData("2026-12-17 00:15:00", false)]
    [InlineData("2026-12-15 15:30:00", false)]
    public async Task WithoutMatchingCandleOnlyDatedUpdatesOnTheActualClosingDateCanSupportPlanning(
        string timestamp, bool accepted)
    {
        using var db = await Prepare("SENSEX");
        await AddExpirySessions(db, "SENSEX");
        var clock = new Clock(DateTimeOffset.Parse("2026-12-17T00:50:00+05:30"));
        using var http = new HttpClient(new Fixture("SENSEX")
        {
            Timestamp = timestamp, MissingOptions = true,
            Daily = [["2026-12-15T00:00:00+0530", 24900, 25300, 24800, 25123, 0]]
        });
        var service = new OptionChainService(db, Settings, Cipher, http, clock);
        if (!accepted)
        {
            await FluentActions.Awaiting(() => service.RefreshAsync("alice", "SENSEX", default))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*2026-12-16*");
            return;
        }
        var levels = (await service.RefreshAsync("alice", "SENSEX", default)).Levels!;
        levels.Basis.Should().Be("last-session");
        levels.Spot.Should().Be(25000);
        levels.FromDailyClose.Should().BeFalse();
        levels.SpotObservedAt.Should().Be(DateTimeOffset.Parse("2026-12-16T17:20:00+05:30"));
        levels.Warnings.Should().Contain(x => x.Contains("post-close"));
    }

    [Fact]
    public async Task StaleLiveSpotCannotUseAPreviousDailyClose()
    {
        using var db = await Prepare();
        using var http = new HttpClient(new Fixture("NIFTY50") { Timestamp = "2026-12-16 11:02:29", MissingOptions = true });
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now));
        await FluentActions.Awaiting(() => service.RefreshAsync("alice", "NIFTY50", default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*live*");
    }

    [Fact]
    public async Task LastSessionQuotesAndDailyPublicationGraceRemainDistinct()
    {
        using var db = await Prepare();
        using var http = new HttpClient(new Fixture("NIFTY50") { Timestamp = "2026-12-16 15:30:00",
            Oil = new { instrument_token = 202, last_price = 6300, timestamp = "2026-12-16 16:02:58" } });
        var service = new OptionChainService(db, Settings, Cipher, http, new Clock(Now.AddHours(5)));
        var levels = (await service.RefreshAsync("alice", "NIFTY50", default)).Levels!;
        levels.Basis.Should().Be("last-session");
        levels.IndiaVix!.Delayed.Should().BeTrue();
        levels.CrudeOil!.Delayed.Should().BeFalse();
        levels.CrudeOil.ObservedAt.Should().BeAfter(levels.SpotObservedAt);
        levels.Charts.Single(x => x.Timeframe == "1D").Support.Should().Be(24999);
        levels.Charts.Single(x => x.Timeframe == "1W").Support.Should().Be(24500);
    }

    [Fact]
    public void FilteredExpiriesAndQuoteValidationPreserveAllStrikesAndIgnoreStaleOrMismatchedOi()
    {
        var today = new DateOnly(2026, 12, 16);
        var listed = Enumerable.Range(1, 400).Select(i => new Contract($"CE{i}", (uint)i, today, 25000 + i, true, false)).ToList();
        foreach (var month in new[] { 0, 1, 2, 4 })
            listed.Add(new($"PE{month}", 500, today.AddDays(10).AddMonths(month), 24900, false, true));
        var warnings = new List<string>();
        var selected = SelectExpiries(listed, today, warnings, out _);
        selected.Should().HaveCount(403);
        var quotes = selected.ToDictionary(c => c.Key, c => new Interest(c.Token, Now, c.Token));
        quotes["CE400"] = new(400, Now.AddDays(-1), 90000);
        quotes["CE399"] = new(123, Now, 100000);
        var levels = Options(selected, quotes, 25000, at => at == Now, warnings);
        levels.Should().HaveCount(4);
        levels[0].Resistance.Should().Be(25398);
        levels[0].Support.Should().BeNull();
        levels[1].Support.Should().Be(24900);
        warnings.Should().ContainSingle();
    }

    [Fact]
    public void SwingsRequireTwoFollowingBarsAndWeeklyCandlesDoNotSplitAtYearEnd()
    {
        var bars = Enumerable.Range(0, 5).Select(i => new Bar(Now.AddDays(i), 102, 98, 100)).ToArray();
        bars[2] = new(Now.AddDays(2), 115, 95, 100);
        Chart("5m", bars.Take(4), 96).Support.Should().BeNull();
        Chart("5m", bars, 96).Support.Should().Be(95);
        var dates = new[] { "2025-12-31", "2026-01-02", "2026-01-05" };
        var week = Weeks(dates.Select(d => new Bar(DateTimeOffset.Parse(d + "T00:00:00+05:30"), 102, 98, 100)),
            new DateOnly(2026, 1, 6), new Dictionary<DateOnly, OptionsExchangeSession>()).Single();
        week.At.Day.Should().Be(2);
    }
}
