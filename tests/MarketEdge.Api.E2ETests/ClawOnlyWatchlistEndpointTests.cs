using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class ClawOnlyWatchlistEndpointTests
{
    [Fact]
    public async Task ProductionRoutesExposeOwnerControlsWithoutLegacyWorkloads()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers(options => options.Conventions.Add(new PaperPortfolioRoutes()))
            .AddApplicationPart(typeof(PortfoliosController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        var collection = Assert.Single(endpoints, e => e.RoutePattern.RawText == "api/portfolios");
        Assert.Equal(["GET"], collection.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods);
        var routes = endpoints.Select(e => e.RoutePattern.RawText!).ToArray();
        Assert.DoesNotContain(routes, path => path.Contains("/calendar") || path.Contains("/agent/") || path.Contains("/grants/") ||
            path.StartsWith("api/telegram/transport") || path.Contains("/{id:guid}/telegram/"));
        foreach (var suffix in new[] { "daily/start", "daily/stop", "watchlist/run", "watchlist/runs", "watchlist/{jobId:guid}/stop", "activity" })
            Assert.Contains($"api/portfolios/{{id:guid}}/{suffix}", routes);
        Assert.Contains("api/portfolios/monitor", routes);
        Assert.Contains("api/portfolios/catalog", routes);
    }

    [Fact]
    public async Task OwnerCanRequestAReviewButCannotSubmitSelectionsToAgentRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Portfolios:Enabled"] = "true", ["AzureAd:Enabled"] = "true",
            ["AzureAd:TenantId"] = Guid.NewGuid().ToString(), ["AzureAd:ClientId"] = Guid.NewGuid().ToString()
        });
        builder.AddMarketEdgeAuth();
        builder.Services.AddDbContext<MarketEdgeDbContext>(); // Retired routes must not touch the database.
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<PortfolioExceptionFilter>();
        builder.Services.AddScoped<PortfolioService>();
        builder.Services.AddScoped<SwingPortfolioContextService>();
        builder.Services.AddControllers().AddApplicationPart(typeof(PortfoliosController).Assembly);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.Use((ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                ctx.Request.Headers.ContainsKey("X-Test-Planner") ? new Claim("roles", "Portfolio.Plan") : new Claim("scp", "access_as_user"),
                new Claim("oid", Guid.NewGuid().ToString()),
                new Claim("tid", Guid.NewGuid().ToString())
            }, "fixture"));
            return next(ctx);
        });
        app.UseAuthorization();
        app.MapControllers();
        app.MapFallbackToFile("index.html").AllowAnonymous();
        await app.StartAsync();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        Assert.Single(endpoints, e => e.RoutePattern.RawText == "api/portfolios/{id:guid}/watchlist/run");
        Assert.DoesNotContain(endpoints, e => e.RoutePattern.RawText is "api/portfolios/{id:guid}/agent/preview/submit"
            or "api/portfolios/{id:guid}/agent/preview/finalists/submit" or "api/portfolios/{id:guid}/agent/preview/reconcile");
        foreach (var suffix in new[] { "context", "plan", "screen/reserve", "watchlist/reconcile", "screen", "finalists", "finalists/submit",
            "preview/screen", "preview/reserve", "preview/finalists", "preview/save", "preview/{proposalId:guid}/add" })
        {
            var endpoint = Assert.Single(endpoints, e => e.RoutePattern.RawText == $"api/portfolios/{{id:guid}}/agent/{suffix}");
            Assert.Equal(PortfolioIdentity.Planning, endpoint.Metadata.GetMetadata<IAuthorizeData>()?.Policy);
        }
        using var client = app.GetTestClient();
        var path = $"/api/portfolios/{Guid.NewGuid()}";
        using var invalid = await client.PostAsJsonAsync($"{path}/watchlist/run", new { tickers = new[] { "TCS" } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var context = await client.GetAsync($"{path}/agent/context");
        using var publish = await client.PostAsync($"{path}/agent/plan", null);
        using var reconcile = await client.PostAsync($"{path}/agent/watchlist/reconcile", null);
        Assert.Equal(HttpStatusCode.Forbidden, context.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, reconcile.StatusCode);
        using var screen = await client.GetAsync($"{path}/agent/screen");
        Assert.Equal(HttpStatusCode.Forbidden, screen.StatusCode);
        using var preview = await client.GetAsync($"{path}/agent/preview/screen");
        Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        foreach (var suffix in new[] { "finalists", "finalists/submit", "screen/reserve", "preview/reserve", "preview/finalists",
            "preview/save", $"preview/{Guid.NewGuid():D}/add" })
        {
            using var refused = await client.PostAsync($"{path}/agent/{suffix}", null);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        client.DefaultRequestHeaders.Add("X-Test-Planner", "1");
        using var retiredContext = await client.GetAsync($"{path}/agent/context");
        using var retiredPlan = await client.PostAsync($"{path}/agent/plan", null);
        Assert.Equal(HttpStatusCode.Gone, retiredContext.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, retiredPlan.StatusCode);
        using var scheduledPreview = await client.GetAsync($"{path}/agent/preview/screen?scheduledSession=");
        using var scheduledReserve = await client.PostAsJsonAsync($"{path}/agent/preview/reserve?scheduledSession=2024-01-04",
            new { snapshotId = "fixture", targetSession = "2024-01-05" });
        using var scheduledFinalists = await client.PostAsJsonAsync($"{path}/agent/preview/finalists?scheduledSession=2024-01-04",
            new { snapshotId = "fixture", tickers = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, scheduledPreview.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, scheduledReserve.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, scheduledFinalists.StatusCode);
        using var datedApproval = await client.PostAsJsonAsync($"{path}/agent/preview/{Guid.NewGuid():D}/add?scheduledSession=2024-01-04",
            new { tickers = new[] { "MANKIND" } });
        using var inventedTerms = await client.PostAsJsonAsync($"{path}/agent/preview/{Guid.NewGuid():D}/add",
            new { tickers = new[] { "MANKIND" }, trigger = 123 });
        Assert.Equal(HttpStatusCode.BadRequest, datedApproval.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, inventedTerms.StatusCode);
        using var datedBody = await client.PostAsJsonAsync($"{path}/agent/preview/reserve",
            new { snapshotId = "fixture", targetSession = "2024-01-05", scheduledSession = "2024-01-04" });
        Assert.Equal(HttpStatusCode.BadRequest, datedBody.StatusCode);
    }
}
