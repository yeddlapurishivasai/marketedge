using System.Reflection;
using System.Security.Claims;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioPositionPolicyTests
{
    [Fact]
    public async Task PositionActionRouteRequiresApplicationExecutionRoleBeforeCheckingTheRequestedCapability()
    {
        var method = Assert.Single(typeof(PortfolioAgentController).GetMethods(),
            m => m.GetCustomAttribute<HttpPostAttribute>()?.Template == "position-actions");
        var policy = Assert.Single(method.GetCustomAttributes<AuthorizeAttribute>()).Policy;
        Assert.Equal(PortfolioIdentity.Execution, policy);
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:Enabled"] = "true",
            ["AzureAd:TenantId"] = Guid.NewGuid().ToString(),
            ["AzureAd:ClientId"] = Guid.NewGuid().ToString()
        });
        builder.AddMarketEdgeAuth();
        await using var app = builder.Build();
        var authorization = app.Services.GetRequiredService<IAuthorizationService>();
        static ClaimsPrincipal Caller(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));
        Assert.True((await authorization.AuthorizeAsync(Caller(new Claim("roles", "Portfolio.Execute")), null, policy!)).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(Caller(new Claim("roles", "Portfolio.Plan")), null, policy!)).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(Caller(new Claim("roles", "Api.Access")), null, policy!)).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(Caller(new Claim("roles", "Portfolio.Execute"),
            new Claim("scp", "access_as_user")), null, policy!)).Succeeded);
    }
}
