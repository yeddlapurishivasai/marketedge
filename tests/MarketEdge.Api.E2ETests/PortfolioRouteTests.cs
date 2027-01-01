using MarketEdge.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioRouteTests
{
    [Fact]
    public async Task OwnerControlsAreAvailableWithoutAgentOrListenerRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(PortfoliosController).Assembly);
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
}
