using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioKiteSessionTests
{
    [PortfolioSqlFact]
    public async Task ConnectedAgentUsesOnlyCurrentOwnersSavedLoginAndReturnsOnlyCandleData()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var now = new DateTimeOffset(2036, 1, 7, 4, 17, 0, TimeSpan.Zero);
        fixture.Clock.Now = now;
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var actor = owner with { PrincipalId = Guid.NewGuid() };
        var executor = actor;
        var role = PortfolioIdentity.Execution;
        var settings = new OptionsSettings
        {
            KiteApiKey = "fixture-app", KiteApiSecret = "fixture-secret",
            KiteRedirectUrl = "http://localhost/api/india/options/connection/callback",
            TokenEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        };
        var cipher = new OptionsTokenCipher(settings);
        var key = $"{owner.TenantId:D}:{owner.PrincipalId:D}";
        var ticker = "PAPER-NSE";
        var window = now.AddMinutes(-2);
        Guid india, us;
        async Task SaveLogin(string user, string value, DateTime expires)
        {
            await using var db = fixture.Open();
            var row = await db.OptionsConnections.SingleOrDefaultAsync(b => b.UserKey == user);
            if (row is null) { row = new BrokerConnection { UserKey = user }; db.Add(row); }
            row.Status = "connected";
            row.UpdatedAt = fixture.Clock.Now.UtcDateTime;
            row.LoginAt = now.AddDays(-1).UtcDateTime;
            row.ExpiresAt = expires;
            row.EncryptedToken = cipher.Encrypt(row.UserKey, value);
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            var req = new PortfolioCreateRequest("Paper", "india", 1000, null, "fixture");
            india = (await service.CreateAsync(owner, req, default)).Id;
            us = (await service.CreateAsync(owner, req with { Market = "us" }, default)).Id;
            var open = window.AddMinutes(-30);
            db.Add(new PortfolioExchangeSession("india", DateOnly.FromDateTime(now.UtcDateTime), open, open.AddHours(6),
                "fixture", open.AddDays(-1)));
            db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = india, Ticker = ticker, Quantity = 1,
                Entry = 100, EntryCost = 101, InitialStop = 90, CurrentStop = 90, OpenedAt = open });
            var date = DateOnly.FromDateTime(now.UtcDateTime);
            var plan = new PortfolioPlan { Id = Guid.NewGuid(), PortfolioId = india, ProfileVersion = 1,
                TargetSession = date, AsOfSession = date.AddDays(-1), SnapshotId = "fixture", SourceDigest = "fixture",
                At = open.AddHours(-12), Active = true };
            db.Add(plan);
            foreach (var (symbol, active) in new[] { ("WATCH", true), ("REMOVED", false) })
                db.Add(new PortfolioWatchItem { Id = Guid.NewGuid(), PortfolioId = india, PlanId = plan.Id,
                    Ticker = symbol, Status = active ? "active" : "removed", Rank = 1, Reason = "fixture", Confidence = 75,
                    Trigger = 100, MaxEntry = 101, Stop = 90, MaxQuantity = 1, SetupKey = symbol,
                    FirstSession = date, LastSession = date.AddDays(1) });
            await db.SaveChangesAsync();
            await service.SetGrantAsync(owner, india, executor.PrincipalId, new(false, true), default);
            await service.SetGrantAsync(owner, us, executor.PrincipalId, new(false, true), default);
        }

        var provider = new StubKite();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Portfolios:Enabled"] = "true", ["AzureAd:Enabled"] = "true",
            ["AzureAd:TenantId"] = owner.TenantId.ToString(), ["AzureAd:ClientId"] = Guid.NewGuid().ToString()
        });
        builder.AddMarketEdgeAuth();
        builder.Services.AddControllers().AddApplicationPart(typeof(PortfolioAgentController).Assembly);
        builder.Services.AddScoped(_ => fixture.Open());
        builder.Services.AddSingleton<TimeProvider>(fixture.Clock);
        builder.Services.AddScoped<PortfolioService>();
        builder.Services.AddScoped<SwingPortfolioContextService>();
        builder.Services.AddScoped<PortfolioExceptionFilter>();
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(cipher);
        builder.Services.AddSingleton<IKiteSwingCandleClient>(provider);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.Use((ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("roles", role), new Claim("tid", actor.TenantId.ToString()),
                new Claim("oid", actor.PrincipalId.ToString()) }, "fixture"));
            return next(ctx);
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = app.GetTestClient();
        Task<HttpResponseMessage> Read(Guid? id = null, string? symbol = null, DateTimeOffset? end = null) =>
            client.GetAsync($"/api/portfolios/{id ?? india}/agent/kite-candle?ticker={Uri.EscapeDataString(symbol ?? ticker)}" +
                $"&windowEnd={Uri.EscapeDataString((end ?? window).ToString("O"))}");
        async Task ExpectCode(HttpStatusCode status, string code)
        {
            using var response = await Read();
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
        }

        // Even a connected broker login for the execution principal is not the owner's login.
        await SaveLogin($"{actor.TenantId:D}:{actor.PrincipalId:D}", "wrong-principal", now.AddHours(8).UtcDateTime);
        await ExpectCode(HttpStatusCode.Conflict, "relogin-required");
        await SaveLogin(key, "expired", now.UtcDateTime);
        await ExpectCode(HttpStatusCode.Conflict, "relogin-required");
        Assert.Empty(provider.Tokens);

        await SaveLogin(key, "morning-session", now.AddHours(8).UtcDateTime);
        using (var first = await Read())
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var quote = await first.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(new[] { "observedAt", "price", "source", "ticker" },
                quote.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal(ticker, quote.GetProperty("ticker").GetString());
            Assert.Equal(100.25m, quote.GetProperty("price").GetDecimal());
            Assert.Equal(window, quote.GetProperty("observedAt").GetDateTimeOffset());
            Assert.Equal("zerodha", quote.GetProperty("source").GetString());
            Assert.True(first.Headers.CacheControl?.NoStore);
        }
        await SaveLogin(key, "replacement-session", now.AddHours(8).UtcDateTime);
        Assert.Equal(HttpStatusCode.OK, (await Read()).StatusCode);
        Assert.Equal(new[] { "morning-session", "replacement-session" }, provider.Tokens);
        var close = window.AddMinutes(-30).AddHours(6);
        fixture.Clock.Now = close.AddMinutes(4);
        using (var final = await Read(end: close))
        {
            Assert.Equal(HttpStatusCode.OK, final.StatusCode);
            Assert.Equal(close, (await final.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("observedAt").GetDateTimeOffset());
        }
        fixture.Clock.Now = now;

        role = PortfolioIdentity.Planning;
        Assert.Equal(HttpStatusCode.Forbidden, (await Read()).StatusCode);
        role = PortfolioIdentity.Execution;
        actor = executor with { TenantId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.NotFound, (await Read()).StatusCode);
        actor = executor with { PrincipalId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.NotFound, (await Read()).StatusCode);
        actor = executor;
        Assert.Equal(HttpStatusCode.NotFound, (await Read(us)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(symbol: "OTHER")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Read(end: window.AddMinutes(-5))).StatusCode);
        Assert.Equal(2, provider.Tokens.Count);
        Assert.Equal(HttpStatusCode.OK, (await Read(symbol: "WATCH")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(symbol: "REMOVED")).StatusCode);

        provider.Fetch = () => Task.FromResult<decimal?>(null);
        Assert.Equal(HttpStatusCode.NoContent, (await Read()).StatusCode);
        provider.Fetch = () =>
        {
            fixture.Clock.Now = now.AddMinutes(5);
            return Task.FromResult<decimal?>(100.25m);
        };
        await ExpectCode(HttpStatusCode.Conflict, "not-current-candle");
        fixture.Clock.Now = now;
        provider.Fetch = () => throw new KiteCandleException("quote-permission-denied");
        await ExpectCode(HttpStatusCode.Forbidden, "quote-permission-denied");
        provider.Fetch = async () =>
        {
            await SaveLogin(key, "refreshed-while-fetching", now.AddHours(8).UtcDateTime);
            throw new KiteCandleException("relogin-required");
        };
        await ExpectCode(HttpStatusCode.Conflict, "broker-session-changed");
        provider.Fetch = () => Task.FromResult<decimal?>(100.25m);
        Assert.Equal(HttpStatusCode.OK, (await Read()).StatusCode);
        Assert.Equal("refreshed-while-fetching", provider.Tokens.Last());
        provider.Fetch = () => throw new KiteCandleException("relogin-required");
        await ExpectCode(HttpStatusCode.Conflict, "relogin-required");
        var count = provider.Tokens.Count;
        await ExpectCode(HttpStatusCode.Conflict, "relogin-required");
        Assert.Equal(count, provider.Tokens.Count);
        await using var check = fixture.Open();
        var rejected = await check.OptionsConnections.SingleAsync(b => b.UserKey == key);
        Assert.Equal("relogin-required", rejected.Status);
        Assert.Null(rejected.EncryptedToken);
        Assert.False(await check.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == india));
    }

    private sealed class StubKite : IKiteSwingCandleClient
    {
        public readonly List<string> Tokens = [];
        public Func<Task<decimal?>> Fetch { get; set; } = () => Task.FromResult<decimal?>(100.25m);
        public Task<decimal?> ReadCloseAsync(string apiKey, string accessToken, string symbol, DateTimeOffset candleEnd,
            CancellationToken ct)
        {
            Assert.Equal("fixture-app", apiKey);
            Tokens.Add(accessToken);
            return Fetch();
        }
    }
}
