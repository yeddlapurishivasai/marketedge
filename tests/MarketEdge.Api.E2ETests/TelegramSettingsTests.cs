using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramSettingsTests
{
    private const string TransportRole = "Portfolio.Telegram.Transport";
    private const string Transport = "/api/telegram/transport";

    [Fact]
    public void TransportAcceptsAppServiceSafeMappingButNeverAnAmbiguousOwner()
    {
        var tenant = Guid.NewGuid();
        var workload = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] {
            new Claim("roles", TransportRole), new Claim("idtyp", "app"),
            new Claim("oid", workload.ToString()), new Claim("tid", tenant.ToString())
        }, "fixture"));
        var values = new Dictionary<string, string?> {
            ["Portfolios:Enabled"] = "true",
            [$"Portfolios:Telegram:Transports:{tenant:N}:{workload:N}"] = owner.ToString()
        };
        var auth = new AuthOptions { Enabled = true };
        PortfolioActor Resolve() => TelegramAuthorization.Transport(caller,
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(), auth);
        Assert.Equal(owner, Resolve().PrincipalId);
        values[$"Portfolios:Telegram:Transports:{tenant:D}:{workload:D}"] = Guid.NewGuid().ToString();
        Assert.Equal(403, Assert.Throws<PortfolioError>(() => Resolve()).Status);
    }

    [Fact]
    public void BotCredentialIsRandomizedAndBoundToItsOwnerBot()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Portfolios:Telegram:TokenKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }).Build();
        var cipher = new TelegramTokenCipher(config);
        var bot = new TelegramOwnerBot { TenantId = Guid.NewGuid(), OwnerId = Guid.NewGuid(),
            IntegrationId = Guid.NewGuid(), BotUserId = 123456, Ciphertext = [] };
        var fake = $"123456:{new string('F', 35)}";
        var first = cipher.Protect(bot, fake);
        bot.Ciphertext = cipher.Protect(bot, fake);
        Assert.False(first.SequenceEqual(bot.Ciphertext));
        Assert.Equal(fake, cipher.Unprotect(bot));
        bot.OwnerId = Guid.NewGuid();
        Assert.Equal(503, Assert.Throws<PortfolioError>(() => cipher.Unprotect(bot)).Status);
    }

    [Fact]
    public async Task OwnerPlannerAndTransportRoutesRejectOtherTokenTypesBeforeDatabaseAccess()
    {
        var users = new Callers();
        await using var app = await StartAsync(users);
        using var client = app.GetTestClient();
        var portfolio = $"/api/portfolios/{Guid.NewGuid()}";
        var listener = Guid.NewGuid();
        var routes = new (HttpMethod Method, string Path, object? Body, Caller[] Denied)[]
        {
            (HttpMethod.Get, $"{portfolio}/telegram/settings", null, [users.Planner, users.Executor, users.Transport]),
            (HttpMethod.Put, $"{portfolio}/telegram/settings", new { botVersion = 0, routeVersion = 0,
                enabled = false, notifyPlans = true, notifyTrades = false }, [users.Planner, users.Executor, users.Transport]),
            (HttpMethod.Post, $"{portfolio}/telegram/challenge", new { kind = "owner", botVersion = 0, routeVersion = 0 },
                [users.Planner, users.Executor, users.Transport]),
            (HttpMethod.Post, $"{portfolio}/telegram/outbound/test", new TelegramOutboundTopic("-10012345", 3, 1, 0), users.NotOwner),
            (HttpMethod.Put, $"{portfolio}/telegram/outbound/topic", new TelegramOutboundSave(new("-10012345", 3, 1, 0), new string('A', 48)), users.NotOwner),
            (HttpMethod.Post, $"{portfolio}/telegram/outbound/topic/remove", new TelegramTopicVersions(1, 0), users.NotOwner),
            (HttpMethod.Post, $"{portfolio}/agent/telegram/watchlist", new TelegramWatchlistRequest(Guid.NewGuid()),
                [users.Owner, users.Executor, users.Transport, users.Planner with { Delegated = true }]),
            (HttpMethod.Get, $"{portfolio}/agent/telegram/settings", null, [users.Owner, users.Executor, users.Transport,
                users.Planner with { Delegated = true }]),
            (HttpMethod.Post, $"{Transport}/session", new { listenerId = listener }, users.NotTransport),
            (HttpMethod.Post, $"{Transport}/heartbeat", new { listenerId = listener, botVersion = 1 }, users.NotTransport),
            (HttpMethod.Post, $"{Transport}/verify", new { listenerId = listener, botVersion = 1, code = "fixture",
                senderId = "271", chatId = "271", messageThreadId = (int?)null, chatType = "private", isForum = false },
                users.NotTransport)
        };
        foreach (var route in routes)
        {
            using var anonymous = await SendAsync(client, null, route.Method, route.Path, route.Body);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            foreach (var caller in route.Denied)
            {
                using var denied = await SendAsync(client, caller, route.Method, route.Path, route.Body);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
        }

        // A transport app role alone is not an owner mapping. Neither half of the composite key suffices.
        foreach (var caller in new[] { users.Transport with { Oid = Guid.NewGuid() }, users.Transport with { Tid = Guid.NewGuid() } })
        {
            using var unmapped = await SendAsync(client, caller, HttpMethod.Post, $"{Transport}/session", new { listenerId = listener });
            Assert.Contains(unmapped.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        }
    }

    private sealed record Caller(Guid Tid, Guid Oid, string? Role = null, bool Delegated = false);

    private sealed class Callers
    {
        public Caller Owner { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Delegated: true);
        public Caller Planner { get; }
        public Caller Executor { get; }
        public Caller Transport { get; }
        public Caller[] NotTransport => [Owner, Planner, Executor, Transport with { Delegated = true }];
        public Caller[] NotOwner => [Planner, Executor, Transport];

        public Callers()
        {
            Planner = new(Owner.Tid, Guid.NewGuid(), PortfolioIdentity.Planning);
            Executor = new(Owner.Tid, Guid.NewGuid(), PortfolioIdentity.Execution);
            Transport = new(Owner.Tid, Guid.NewGuid(), TransportRole);
        }
    }

    private static async Task<WebApplication> StartAsync(Callers users, SwingPortfolioPaperFlowFixture? fixture = null)
    {
        // No appsettings, user secrets, host-supplied Telegram configuration or real bearer tokens.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Portfolios:Enabled"] = "true", ["AzureAd:Enabled"] = "true",
            ["AzureAd:Instance"] = "https://login.invalid/",
            ["AzureAd:TenantId"] = users.Owner.Tid.ToString("D"), ["AzureAd:ClientId"] = Guid.NewGuid().ToString("D"),
            ["Portfolios:Telegram:TokenKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            [$"Portfolios:Telegram:Transports:{users.Transport.Tid:D}:{users.Transport.Oid:D}"] = users.Owner.Oid.ToString("D")
        });
        builder.Services.AddRouting();
        builder.AddMarketEdgeAuth();
        if (fixture is null) builder.Services.AddDbContext<MarketEdgeDbContext>(); // No provider: denied requests must not query.
        else builder.Services.AddScoped(_ => fixture.Open());
        builder.Services.AddSingleton<TimeProvider>(fixture?.Clock ?? TimeProvider.System);
        builder.Services.AddSingleton<TelegramTokenCipher>();
        builder.Services.AddSingleton<ITelegramTopicTestSender, FixtureTopicSender>();
        builder.Services.AddScoped<TelegramSettingsService>();
        builder.Services.AddScoped<PortfolioExceptionFilter>();
        builder.Services.AddScoped<PortfolioService>();
        builder.Services.AddSingleton<IOfficialExchangeCalendar, FixtureOfficialCalendar>();
        builder.Services.AddScoped<SwingPortfolioContextService>();
        builder.Services.AddControllers().AddApplicationPart(typeof(PortfoliosController).Assembly);
        var app = builder.Build();
        app.UseAuthentication();
        app.Use((ctx, next) =>
        {
            var headers = ctx.Request.Headers;
            if (headers.TryGetValue("X-Fixture-Tid", out var tid))
            {
                var claims = new List<Claim> { new("tid", tid.ToString()), new("oid", headers["X-Fixture-Oid"].ToString()) };
                if (headers.TryGetValue("X-Fixture-Role", out var role)) claims.Add(new("roles", role.ToString()));
                var delegated = headers.ContainsKey("X-Fixture-Delegated");
                if (delegated) claims.Add(new("scp", "access_as_user"));
                claims.Add(new("idtyp", delegated ? "user" : "app"));
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test-server"));
            }
            return next(ctx);
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Caller? caller, HttpMethod method,
        string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (caller is not null)
        {
            request.Headers.Add("X-Fixture-Tid", caller.Tid.ToString("D"));
            request.Headers.Add("X-Fixture-Oid", caller.Oid.ToString("D"));
            if (caller.Role is not null) request.Headers.Add("X-Fixture-Role", caller.Role);
            if (caller.Delegated) request.Headers.Add("X-Fixture-Delegated", "1");
        }
        return await client.SendAsync(request);
    }

    private static void Fields(JsonElement value, params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
}
