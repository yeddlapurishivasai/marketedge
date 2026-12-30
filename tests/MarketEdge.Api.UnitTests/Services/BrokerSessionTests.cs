using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class BrokerSessionTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T05:45:00+05:30");
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private readonly Clock _clock = new();
    private readonly PortfolioActor _alice = new(Guid.NewGuid(), Guid.NewGuid());
    private readonly EphemeralDataProtectionProvider _keys = new();
    private static readonly BrokerSetup Kite = new("zerodha", "Primary", "api-key", "private-secret", false);

    private static MarketEdgeDbContext AccountsDb() => new(new DbContextOptionsBuilder<MarketEdgeDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    [Fact]
    public async Task MultipleAccountsAndTenantIsolationSurviveExpiryAndCredentialsChanges()
    {
        using var db = AccountsDb();
        var broker = new BrokerSessions(db, _keys, _clock);
        var first = await broker.ConfigureAsync(_alice, null, Kite, default);
        var other = await broker.ConfigureAsync(_alice, null, Kite with { KeyId = "other" }, default);
        var a = await broker.GetAsync(_alice, first.Id, default);
        var b = await broker.GetAsync(_alice, other.Id, default);
        var expiry = _clock.Now.AddHours(1);
        await broker.ConnectAsync(a, new("AB1234", "first-token", expiry.AddHours(1)), default);
        await Assert.ThrowsAsync<PortfolioError>(() => broker.ConnectAsync(b, new("AB1234", "duplicate", expiry), default));
        await broker.ConnectAsync(b, new("CD2345", "second-token", expiry), default);
        var selected = await broker.DataAsync(_alice, default, b.Id);
        Assert.Equal("second-token", selected.Token);
        await broker.CheckAsync(selected.Account, default, b.Id);
        Assert.Equal("first-token", (await broker.DataAsync(_alice, default)).Token);
        Assert.DoesNotContain("private-secret", a.ProtectedCredentials);
        Assert.DoesNotContain("first-token", a.ProtectedToken);
        Assert.DoesNotContain("AB1234", JsonSerializer.Serialize(await broker.ListAsync(_alice, default)));
        foreach (var owner in new[] { _alice with { TenantId = Guid.NewGuid() }, _alice with { PrincipalId = Guid.NewGuid() } })
        {
            Assert.Empty(await broker.ListAsync(owner, default));
            await Assert.ThrowsAsync<PortfolioError>(() => broker.DataAsync(owner, default, b.Id));
            Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
                broker.DisconnectAsync(owner, first.Id, true, default))).Status);
        }
        await broker.SetDefaultAsync(_alice, b.Id, default);
        var chosen = await broker.DataAsync(_alice, default);
        Assert.Equal(("other", "second-token"), (chosen.Key, chosen.Token));
        await broker.ConnectAsync(b, new("CD2345", "renewed-token", expiry), default);
        Assert.Equal("broker-session-changed", (await Assert.ThrowsAsync<PortfolioError>(
            () => broker.CheckAsync(chosen.Account, default))).Message);
        await Assert.ThrowsAsync<PortfolioError>(() => broker.ConnectAsync(b, new("AB1234", "wrong", expiry), default));
        _clock.Now = expiry;
        var expired = (await broker.ListAsync(_alice, default)).Single(x => x.IsDataDefault);
        Assert.Equal("relogin-required", expired.Status);
        Assert.Null(b.ProtectedToken);
        await Assert.ThrowsAsync<PortfolioError>(() => broker.DataAsync(_alice, default));
        await broker.ConfigureAsync(_alice, a.Id, Kite with { Secret = "replacement" }, default);
        Assert.Null(a.ProtectedToken);
        b.ProtectedCredentials = a.ProtectedCredentials;
        Assert.Throws<CryptographicException>(() => broker.Keys(b));
    }

    [Fact]
    public async Task KiteCallbackIsBrowserBoundSingleUseAndExpiresNextDayAtSixIst()
    {
        using var db = DbContextFactory.Create();
        var sessions = new BrokerSessions(db, _keys, _clock);
        var setup = await sessions.ConfigureAsync(_alice, null, Kite, default);
        var calls = 0;
        using var http = new HttpClient(new Handler(async req =>
        {
            ++calls;
            Assert.Equal("https://api.kite.trade/session/token", req.RequestUri!.AbsoluteUri);
            Assert.Contains("request_token=exchange", await req.Content!.ReadAsStringAsync());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                { status = "success", data = new { user_id = "USER01", api_key = Kite.KeyId, access_token = "access" } }) };
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Brokers:KiteRedirectUrl"] = "https://example.org/api/india/brokers/zerodha/callback",
                ["AzureAd:TenantId"] = _alice.TenantId.ToString(), ["MarketEdge:RootAdminObjectId"] = _alice.PrincipalId.ToString() }).Build();
        var controller = new BrokersController(sessions, new(http, _clock), new AuthOptions { Enabled = true },
            config, _keys, _clock, NullLogger<BrokersController>.Instance)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var claims = new ClaimsIdentity([new Claim("tid", _alice.TenantId.ToString()),
            new Claim("oid", _alice.PrincipalId.ToString()), new Claim("roles", "Api.Access")], "test");
        controller.HttpContext.User = new ClaimsPrincipal(claims);
        Assert.Equal(403, (await Assert.ThrowsAsync<PortfolioError>(() => controller.List(default))).Status);
        claims.AddClaim(new Claim("scp", "access_as_user"));
        var response = Assert.IsType<OkObjectResult>(await controller.Login(setup.Id, new(null), default));
        var url = new Uri(JsonSerializer.SerializeToElement(response.Value).GetProperty("loginUrl").GetString()!);
        Assert.Equal("kite.zerodha.com", url.Host);
        var state = QueryHelpers.ParseQuery(url.Query)["redirect_params"].ToString()["state=".Length..];
        var cookie = controller.Response.Headers.SetCookie.ToString().Split(';')[0];
        async Task<string?> Callback(string? value)
        {
            controller.ControllerContext.HttpContext = new DefaultHttpContext();
            if (value != null) controller.Request.Headers.Cookie = value;
            return Assert.IsType<RedirectResult>(await controller.Callback(state, "exchange", default)).Url;
        }
        Assert.Equal("/india/brokers?login=failed", await Callback(null));
        Assert.Equal("/india/brokers?login=connected", await Callback(cookie));
        Assert.Equal("/india/brokers?login=failed", await Callback(cookie));
        Assert.Equal(1, calls);
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T06:00:00+05:30"),
            (await sessions.DataAsync(_alice, default)).Account.ExpiresAt);
    }

    [Theory]
    [InlineData("Sahi Main", "sahi_sk_example", "API key starting with pk_")]
    [InlineData("sahi_sk_example", "pk_key", "API key starting with pk_")]
    [InlineData("pk_key", "authenticator-seed", "API secret starting with sahi_sk_")]
    public async Task SahiRejectsMisplacedValuesBeforeSavingOrSending(string key, string secret, string expected)
    {
        using var db = AccountsDb();
        var sessions = new BrokerSessions(db, _keys, _clock);
        var setup = new BrokerSetup("sahi", "Main", key, secret, false);
        await Assert.ThrowsAsync<PortfolioError>(() => sessions.ConfigureAsync(_alice, null, setup, default));
        Assert.Empty(db.BrokerAccounts);
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected network call")));
        var client = new BrokerLoginClient(http, _clock);
        var error = await Assert.ThrowsAsync<PortfolioError>(() =>
            client.SahiAsync(new(key, secret), false, null, default));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain(secret, error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("012345")]
    public async Task SahiVerifiesProfileWithReadScopesAndReturnsSameMorningExpiry(string? code)
    {
        var expiry = DateTimeOffset.Parse("2026-12-18T06:00:00+05:30");
        using var http = new HttpClient(new Handler(async req =>
        {
            Assert.Equal("application/json", req.Headers.Accept.ToString());
            Assert.Equal("MarketEdge/1.0", req.Headers.UserAgent.ToString());
            if (req.RequestUri!.AbsoluteUri == "https://apis.sahi.com/api/v1/apikeys/token")
            {
                Assert.True(req.Content!.Headers.ContentLength > 0);
                Assert.Equal("application/json", req.Content.Headers.ContentType?.ToString());
                var body = await req.Content!.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("pk_key", body.GetProperty("key_id").GetString());
                Assert.Equal("sahi_sk_example", body.GetProperty("secret").GetString());
                Assert.Equal(code != null, body.TryGetProperty("totp", out var totp));
                if (code != null) Assert.Equal(code, totp.GetString());
                Assert.Equal(new[] { "profile.read", "marketdata.read" }, body.GetProperty("scopes").Deserialize<string[]>());
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                    { access_token = "test-token", expires_at = expiry, scope = "marketdata.read profile.read", token_type = "Bearer" }) };
            }
            Assert.Equal("https://direct.sahi.com/v1/profile", req.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer test-token", req.Headers.Authorization?.ToString());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { user_id = "SAHI01" }) };
        }));
        var client = new BrokerLoginClient(http, _clock);
        var result = await client.SahiAsync(new("pk_key", "sahi_sk_example"), code != null, code, default);
        Assert.Equal(new VerifiedLogin("SAHI01", "test-token", expiry), result);
    }

    [Fact]
    public async Task ApprovedRegularKeyDenialDistinguishesAccountAccessWithoutExposingBrokerText()
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = JsonContent.Create(new { code = "Forbidden", message = "private broker message" })
        })));
        var client = new BrokerLoginClient(http, _clock);
        var error = await Assert.ThrowsAsync<PortfolioError>(() =>
            client.SahiAsync(new("pk_example1234", "sahi_sk_example"), false, null, default));
        Assert.Equal(403, error.Status);
        Assert.Contains("ending in 1234", error.Message);
        Assert.Contains("verify API access", error.Message);
        Assert.DoesNotContain("pk_example", error.Message);
        Assert.DoesNotContain("private broker message", error.Message);
        Assert.DoesNotContain("profile.read", error.Message);
    }

    [Theory]
    [InlineData(403, "", false, "empty response")]
    [InlineData(403, "Access denied", false, "plain text")]
    [InlineData(403, """{"code":"Unexpected"}""", false, "unrecognized 403")]
    [InlineData(403, """{"code":"Forbidden"}""", true, "API keys are enabled")]
    [InlineData(400, """{"code":"InvalidRequest"}""", false, "profile.read and marketdata.read")]
    [InlineData(401, """{"code":"InvalidTotp"}""", true, "authenticator code")]
    public async Task SahiDenialDoesNotAssumeMissingDailyApproval(int status, string body, bool totp, string expected)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(body) })));
        var client = new BrokerLoginClient(http, _clock);
        var error = await Assert.ThrowsAsync<PortfolioError>(() =>
            client.SahiAsync(new("pk_key", "sahi_sk_example"), totp, totp ? "123456" : null, default));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("Approve the key", error.Message);
        Assert.NotEqual(401, error.Status);
    }

    [Fact]
    public async Task SahiHtmlDenialReportsOnlyMaskedKeyAndSafeSupportDetails()
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<html>private response sahi_sk_example</html>", System.Text.Encoding.UTF8, "text/html")
        })));
        var client = new BrokerLoginClient(http, _clock);
        var error = await Assert.ThrowsAsync<PortfolioError>(() =>
            client.SahiAsync(new("pk_example1234", "sahi_sk_example"), false, null, default));
        Assert.Contains("API key ending in 1234", error.Message);
        Assert.Contains("HTTP 403 (HTML) at 2026-12-18 05:45:00 IST", error.Message);
        Assert.DoesNotContain("example", error.Message);
        Assert.DoesNotContain("private response", error.Message);
    }

    [Fact]
    public async Task SahiOrderLoginRequiresExplicitPermissionAndAllTradingScopes()
    {
        var expiry = _clock.Now.AddMinutes(10);
        var scopes = new[] { "profile.read", "marketdata.read", "orders.read", "orders.write", "positions.read", "funds.read" };
        var grant = false;
        using var http = new HttpClient(new Handler(async req =>
        {
            if (req.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { user_id = "S01" }) };
            var body = await req.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(scopes, body.GetProperty("scopes").Deserialize<string[]>());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test-token",
                expires_at = expiry, scope = string.Join(" ", grant ? scopes : scopes[..^1]), token_type = "Bearer" }) };
        }));
        var client = new BrokerLoginClient(http, _clock);
        var key = new BrokerKeys("pk_key", "sahi_sk_example");
        await Assert.ThrowsAsync<PortfolioError>(() => client.SahiAsync(key, false, null, default, true));
        grant = true;
        var verified = await client.SahiAsync(key, false, null, default, true);
        await using var db = AccountsDb();
        var sessions = new BrokerSessions(db, _keys, _clock);
        var link = await sessions.ConfigureAsync(_alice, null, new("sahi", "My account", key.KeyId, key.Secret, false), default);
        var account = await sessions.GetAsync(_alice, link.Id, default);
        await sessions.ConnectAsync(account, verified, default);
        Assert.Equal(account.Id, (await sessions.DataAsync(_alice, default, link.Id, true)).Account.Id);
        await sessions.ConnectAsync(account, verified with { SahiOrders = false }, default);
        await Assert.ThrowsAsync<PortfolioError>(() => sessions.DataAsync(_alice, default, link.Id, true));
    }

    [Fact]
    public async Task SahiRefusesTradingScopeBeforeReadingProfile()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Equal("apis.sahi.com", req.RequestUri?.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                { access_token = "test-token", scope = "profile.read marketdata.read orders.write" }) });
        }));
        var client = new BrokerLoginClient(http, _clock);
        var error = await Assert.ThrowsAsync<PortfolioError>(() => client.SahiAsync(new("pk_key", "sahi_sk_example"), false, null, default));
        Assert.Equal(403, error.Status);
    }

    [Fact]
    public async Task SahiCandleUsesMasterIdAndCompletedWindowWithNoTokenOnAssetsHost()
    {
        var end = _clock.Now;
        var start = end.AddMinutes(-5).ToUnixTimeMilliseconds();
        var handler = new Handler(req =>
        {
            if (req.RequestUri!.Host == "assets.sahi.com")
            {
                Assert.Null(req.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    "id,exchange,segment,symbol,instrument_type,series,company_name\n1,BSE,BSE,ABC,STK,EQ,ABC\n123,NSE,NSE,ABC,STK,EQ,\"Company, Ltd\"") });
            }
            Assert.Equal("Bearer token", req.Headers.Authorization?.ToString());
            Assert.Equal($"https://direct.sahi.com/v1/marketdata/candles?instrument_id=123&size=5m&from={start}&to={end.ToUnixTimeMilliseconds()-1}&include_partial=false", req.RequestUri.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                { instrument_id = 123, size = "5m", has_more = false, candles = new[] { new[] { start, 1200, 1300, 1100, 1234, 45 } } }) });
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(nameof(SahiCandleClient))).Returns(() => new HttpClient(handler, false));
        var client = new SahiCandleClient(factory.Object, _clock);
        using var db = AccountsDb();
        var sessions = new BrokerSessions(db, _keys, _clock);
        var setup = await sessions.ConfigureAsync(_alice, null, new("sahi", "Data", "pk_key", "sahi_sk_example", false), default);
        var account = await sessions.GetAsync(_alice, setup.Id, default);
        await sessions.ConnectAsync(account, new("SAHI01", "token", end.AddMinutes(15)), default);
        var candles = new BrokerCandles(sessions, new Mock<IKiteSwingCandleClient>(MockBehavior.Strict).Object, client);
        await Assert.ThrowsAsync<PortfolioError>(() => candles.ReadAsync(_alice, "ABC", end, default));
        await sessions.SetDefaultAsync(_alice, account.Id, default);
        var quote = await candles.ReadAsync(_alice, "ABC", end, default);
        Assert.Equal("sahi", quote?.Source);
        Assert.Equal(12.34m, quote?.Price);
        Assert.Equal(end, quote?.ObservedAt);
        await sessions.DisconnectAsync(_alice, account.Id, false, default);
        Assert.Null(account.ProtectedToken);
        Assert.True(account.IsDataDefault);
        await Assert.ThrowsAsync<PortfolioError>(() => candles.ReadAsync(_alice, "ABC", end, default));
        var carried = JsonSerializer.SerializeToElement(new { instrument_id = 123, size = "5m", has_more = false,
            candles = new[] { new[] { start, 1200, 1200, 1200, 1200, 0 } } });
        Assert.Null(SahiCandleClient.ReadBar(carried, 123, start));
        Assert.Throws<KiteCandleException>(() => SahiCandleClient.ReadBar(carried, 123, start - 300000));
        Assert.Throws<KiteCandleException>(() => SahiCandleClient.ReadBar(carried, 124, start));
    }
}
