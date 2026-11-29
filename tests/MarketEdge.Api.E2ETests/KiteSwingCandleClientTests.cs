using System.Net;
using System.Text;
using MarketEdge.Api.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class KiteSwingCandleClientTests
{
    private static readonly DateTimeOffset End = new(2025, 1, 2, 3, 50, 0, TimeSpan.Zero);
    private const string Key = "synthetic-key";
    private const string Token = "synthetic-access";
    private const string Canary = "synthetic-private-upstream-data";
    private const string Quote = """{"status":"success","data":{"NSE:M&M":{"instrument_token":42}}}""";
    private const string Start = "2025-01-02T09:15:00+0530";
    private static string Row(string time = Start, string prices = "10,12,8,11") =>
        $"""["{time}",{prices},100]""";
    private static string History(params string[] rows) =>
        """{"status":"success","data":{"candles":[""" + string.Join(',', rows) + "]}}";
    private static HttpResponseMessage Reply(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request, Calls++));
        }
    }

    private static Task<decimal?> Read(HttpClient http, string symbol = "M&M", DateTimeOffset? end = null,
        CancellationToken ct = default) =>
        new KiteSwingCandleClient(http).ReadCloseAsync(Key, Token, symbol, end ?? End, ct);

    [Fact]
    public async Task RotatedCredentialsResolveFreshTokenAndNeverUseQuoteCloseOrAdjacentBar()
    {
        var handler = new Handler((req, n) =>
        {
            var first = n < 2;
            var id = first ? 42 : 420;
            var uri = req.RequestUri!;
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("https://api.kite.trade", uri.GetLeftPart(UriPartial.Authority));
            Assert.Empty(uri.UserInfo);
            Assert.Empty(uri.Fragment);
            Assert.Null(req.Content);
            Assert.Equal("3", Assert.Single(req.Headers.GetValues("X-Kite-Version")));
            Assert.Equal($"token {Key}:{Token}{(first ? 'A' : 'B')}", Assert.Single(req.Headers.GetValues("Authorization")));
            if (n % 2 == 0)
            {
                Assert.Equal("/quote/ohlc?i=NSE%3AM%26M", uri.PathAndQuery);
                return Reply("""{"status":"success","data":{"BSE:M&M":{"instrument_token":7},"NSE:M&M":{"last_price":19,"ohlc":{"close":18},"instrument_token":""" + id + "}}}");
            }
            Assert.Equal($"/instruments/historical/{id}/5minute?from=2025-01-02%2009%3A15%3A00&to=2025-01-02%2009%3A19%3A59",
                uri.PathAndQuery);
            return Reply(History(Row("2025-01-02T09:10:00+0530"), Row(prices: first ? "10,12,8,9.876543" : "10,20,8,17"),
                Row("2025-01-02T09:20:00+05:30")));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://ignored.invalid") };
        var client = new KiteSwingCandleClient(http);
        Assert.Equal(9.876543m, await client.ReadCloseAsync(Key, Token + "A", "m&m", End, default));
        Assert.Equal(17m, await client.ReadCloseAsync(Key, Token + "B", "m&m", End, default));
        Assert.Equal(4, handler.Calls);
        Assert.Empty(http.DefaultRequestHeaders);
    }

    [Theory]
    [InlineData("2025-01-02T03:45:00Z")]
    [InlineData("2025-01-02T09:15:00+05:30")]
    [InlineData("2025-01-01T22:45:00.0000000-0500")]
    public async Task MatchesOriginalInstantWithExplicitOffset(string time)
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote : History(Row(time)))));
        Assert.Equal(11m, await Read(http, end: End.ToOffset(TimeSpan.FromHours(-7))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("2025-01-02T09:15:00+0000")] // Same wall clock but not the same instant.
    [InlineData("2025-01-02T09:15:00.001+0530")]
    [InlineData("2025-01-02T09:14:59+0530")]
    [InlineData("2025-01-02T09:20:00+0530")]
    public async Task MissingExactBarReturnsNull(string time)
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote :
            time == "" ? History() : History(Row(time)))));
        Assert.Null(await Read(http));
    }

    [Fact]
    public async Task DoesNotRoundRequestedEndToAnExistingInterval()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        Assert.Null(await Read(http, end: End.AddTicks(1)));
        Assert.Null(await Read(http, end: End.AddMinutes(1)));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("NSE:M&M")]
    [InlineData("BSE:INFY")]
    [InlineData("https://example.invalid/path")]
    [InlineData("INFY&i=NSE:TCS")]
    [InlineData("INFY\r\n")]
    [InlineData("")]
    public async Task InvalidBareSymbolNeverSent(string symbol)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => Read(http, symbol));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"BSE:M&M":{"instrument_token":42},"NSE:M&MFIN":{"instrument_token":42},"NSE:m&m":{"instrument_token":42}}""")]
    public async Task MissingExactQuoteKeyNeverIssuesHistoricalRequest(string quoteData)
    {
        var handler = new Handler((_, _) => Reply("""{"status":"success","data":""" + quoteData + "}"));
        using var http = new HttpClient(handler);
        Assert.Null(await Read(http));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("""{"instrument_token":0}""")]
    [InlineData("""{"instrument_token":-2}""")]
    [InlineData("""{"instrument_token":4294967296}""")]
    [InlineData("""{"instrument_token":"42"}""")]
    [InlineData("""{"instrument_token":1.5}""")]
    [InlineData("""{"instrument_token":42,"instrument_token":7}""")]
    [InlineData("""{"last_price":42}""")]
    [InlineData("null")]
    public async Task InvalidQuoteBindingFailsBeforeHistory(string quote)
    {
        var handler = new Handler((_, _) => Reply("""{"status":"success","data":{"NSE:M&M":""" + quote + "}}"));
        using var http = new HttpClient(handler);
        await AssertFailure("provider-unavailable", () => Read(http));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("0,12,8,11")]
    [InlineData("10,1000000000.000001,8,11")]
    [InlineData("10,1000000000.0000000000000000000000000001,8,11")]
    [InlineData("10,12,-1,11")]
    [InlineData("10,12,8,0")]
    [InlineData("10,12,8,\"11\"")]
    [InlineData("7,12,8,11")]
    [InlineData("13,12,8,11")]
    [InlineData("10,12,8,7")]
    [InlineData("10,12,8,13")]
    [InlineData("10,12,8")]
    [InlineData("10,12,8,1e100")]
    [InlineData("10,12,8,11.00000000000000000000000000001")]
    public async Task RejectsMalformedOrInconsistentOhlc(string prices)
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote : History(Row(prices: prices)))));
        await AssertFailure("provider-unavailable", () => Read(http));
    }

    [Fact]
    public async Task AcceptsExactInclusiveCapAndDoesNotRoundScientificNotation()
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote :
            History(Row(prices: "1e9,1000000000,1.0,1234567.8900e-5")))));
        Assert.Equal(12.3456789m, await Read(http));
    }

    [Theory]
    [InlineData("2025-01-02T09:15:00")]
    [InlineData("2025-01-02")]
    [InlineData("bad-time")]
    public async Task RefusesToInventOffset(string time)
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote : History(Row(time)))));
        await AssertFailure("provider-unavailable", () => Read(http));
    }

    [Fact]
    public async Task RefusesAmbiguousMatchingBars()
    {
        using var http = new HttpClient(new Handler((_, i) => Reply(i == 0 ? Quote : History(Row(), Row()))));
        await AssertFailure("provider-unavailable", () => Read(http));
    }

    [Theory]
    [InlineData(401, "html", "relogin-required")]
    [InlineData(403, """{"error_type":"TokenException"}""", "relogin-required")]
    [InlineData(400, """{"error_type":"TokenException"}""", "relogin-required")]
    [InlineData(403, """{"error_type":"PermissionException","message":"TokenException"}""", "quote-permission-denied")]
    [InlineData(403, "invalid-json", "quote-permission-denied")]
    [InlineData(429, "quota", "provider-unavailable")]
    [InlineData(502, "html", "provider-unavailable")]
    [InlineData(302, "", "provider-unavailable")]
    [InlineData(200, """{"status":"error"}""", "provider-unavailable")]
    [InlineData(200, "invalid-json", "provider-unavailable")]
    public async Task ErrorsOnEitherReadExposeOnlyReasonCode(int status, string body, string reason)
    {
        foreach (var failingStep in new[] { 0, 1 })
        {
            var handler = new Handler((_, n) =>
            {
                if (n < failingStep) return Reply(Quote);
                var response = Reply(body.StartsWith('{')
                    ? body.Insert(1, $"\"private\":\"{Canary}\",") : body + Canary, (HttpStatusCode)status);
                response.ReasonPhrase = Canary;
                response.Headers.Location = new Uri("https://redacted.invalid/?token=" + Canary);
                return response;
            });
            using var http = new HttpClient(handler);
            await AssertFailure(reason, () => Read(http));
            Assert.Equal(failingStep + 1, handler.Calls);
        }
    }

    [Fact]
    public async Task SanitizesNetworkFailureTimeoutAndOversizedBodyButPreservesCallerCancellation()
    {
        using var network = new HttpClient(new Handler((_, _) => throw new HttpRequestException(Canary)));
        using var timeout = new HttpClient(new Handler((_, _) => throw new TaskCanceledException(Canary)));
        using var large = new HttpClient(new Handler((_, _) => Reply(new string(' ', 33000) + Quote)));
        await AssertFailure("provider-unavailable", () => Read(network));
        await AssertFailure("provider-unavailable", () => Read(timeout));
        await AssertFailure("provider-unavailable", () => Read(large));

        using var cts = new CancellationTokenSource();
        using var cancelled = new HttpClient(new Handler((_, _) =>
        {
            cts.Cancel();
            throw new TaskCanceledException(Canary);
        }));
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(cancelled, ct: cts.Token));
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.DoesNotContain(Canary, ex.ToString());
    }

    [Fact]
    public async Task InvalidCredentialsNeverLeaveProcessOrAppearInException()
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var client = new KiteSwingCandleClient(http);
        await AssertFailure("provider-unavailable", () => client.ReadCloseAsync(Key + ":", Token, "INFY", End, default));
        await AssertFailure("provider-unavailable", () => client.ReadCloseAsync(Key, Token + "\r\n" + Canary, "INFY", End, default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void TypedRegistrationDisablesRedirectsCookiesAndHttpLoggers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKiteSwingCandleClient();
        using var sp = services.BuildServiceProvider();
        Assert.IsType<KiteSwingCandleClient>(sp.GetRequiredService<IKiteSwingCandleClient>());
        var name = nameof(IKiteSwingCandleClient);
        using var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        Assert.InRange(http.Timeout.TotalSeconds, 1, 15);
        var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler d)
        {
            Assert.DoesNotContain("Logging", d.GetType().Name);
            handler = d.InnerHandler!;
        }
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.InRange(sockets.ConnectTimeout.TotalSeconds, 1, 8);
    }

    private static async Task AssertFailure(string reason, Func<Task<decimal?>> read)
    {
        var ex = await Assert.ThrowsAsync<KiteCandleException>(read);
        Assert.Equal(reason, ex.Code);
        Assert.Equal(reason, ex.Message);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(Canary, ex.ToString());
        Assert.DoesNotContain(Key, ex.ToString());
        Assert.DoesNotContain(Token, ex.ToString());
        Assert.DoesNotContain("https://", ex.ToString());
    }
}
