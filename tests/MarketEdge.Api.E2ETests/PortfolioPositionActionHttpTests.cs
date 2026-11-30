using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioPositionActionHttpTests
{
    [PortfolioSqlFact]
    public async Task OneRouteRecordsEntryMarkAndCloseWithoutDuplicatingCashFlows()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var agent = owner with { PrincipalId = Guid.NewGuid() };
        Guid id;
        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            id = (await service.CreateAsync(owner,
                new("Action API", "us", 1000m, null, "fixture", "index_derivatives_intraday"), default)).Id;
            var grant = JsonSerializer.Deserialize<PortfolioGrantRequest>(
                """{"canReadPositions":true,"canOpenPositions":true,"canUpdatePositions":true,"canClosePositions":true}""",
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            await service.SetGrantAsync(owner, id, agent.PrincipalId, grant, default);
        }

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
        await using var app = builder.Build();
        app.UseAuthentication();
        // TestServer is in-memory only. Supply a fixture principal instead of acquiring an Entra token.
        app.Use((ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("roles", PortfolioIdentity.Execution), new Claim("tid", agent.TenantId.ToString()),
                new Claim("oid", agent.PrincipalId.ToString()) }, "fixture"));
            return next(ctx);
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var endpoint = $"/api/portfolios/{id}/agent/position-actions";
        foreach (var malformed in new[] {
            """{"action":"list","requestId":"00000000-0000-0000-0000-000000000001"}""",
            """{"action":"close","action":"list"}""",
            """{"action":"List"}""",
            """{"action":"entry","portfolioId":"00000000-0000-0000-0000-000000000001"}""",
            """{"action":"update","price":3}"""
        })
        {
            using var invalidBody = new StringContent(malformed, System.Text.Encoding.UTF8, "application/json");
            using var rejected = await client.PostAsync(endpoint, invalidBody);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();
        Assert.DoesNotContain(routes, pattern => pattern?.Contains("/agent/positions", StringComparison.Ordinal) == true);
        async Task<JsonElement> Act(object body)
        {
            using var response = await client.PostAsJsonAsync(endpoint, body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var opened = await Act(new { action = "entry", requestId = Guid.NewGuid(), symbol = "TEST NOV 100 CALL",
            instrumentType = "option", direction = "long", quantity = 2, contractMultiplier = 100, price = 3m,
            observedAt = fixture.Clock.Now.AddMinutes(-2), source = "simulated" });
        var positionId = opened.GetProperty("positionId").GetGuid();
        var mark = new { action = "update", requestId = Guid.NewGuid(), positionId, price = 4m,
            observedAt = fixture.Clock.Now.AddMinutes(-1), source = "simulated" };
        var marked = await Act(mark);
        Assert.Equal("updated", marked.GetProperty("status").GetString());
        var listed = await Act(new { action = "list" });
        Assert.Equal(400m, listed.GetProperty("cash").GetDecimal());
        var lot = Assert.Single(listed.GetProperty("positions").EnumerateArray());
        Assert.Equal(3m, lot.GetProperty("entry").GetDecimal());
        Assert.Equal(4m, lot.GetProperty("lastPrice").GetDecimal());
        Assert.Equal(200m, lot.GetProperty("unrealizedPnl").GetDecimal());

        using var invalid = await client.PostAsJsonAsync(endpoint, new { action = "update", requestId = Guid.NewGuid(),
            positionId, price = 4m, observedAt = fixture.Clock.Now, source = "simulated", quantity = 2000 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var closed = await Act(new { action = "close", requestId = Guid.NewGuid(), positionId,
            price = 3.5m, observedAt = fixture.Clock.Now, source = "simulated" });
        Assert.Equal(100m, closed.GetProperty("realizedPnl").GetDecimal());
        Assert.Equal(marked.GetRawText(), (await Act(mark)).GetRawText());
        var final = await Act(new { action = "list" });
        Assert.Empty(final.GetProperty("positions").EnumerateArray());
        Assert.Equal(1100m, final.GetProperty("cash").GetDecimal());
    }
}
