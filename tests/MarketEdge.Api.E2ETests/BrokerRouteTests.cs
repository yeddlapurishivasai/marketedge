using System.Net;
using MarketEdge.Api.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MarketEdge.Api.E2ETests;

public sealed class BrokerRouteTests
{
    [Fact]
    public async Task DisabledAuthCannotManageAccountsAndRetiredApiNeverServesTheSpa()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                    s.ImplementationType?.Assembly == typeof(Program).Assembly).ToList())
                    services.Remove(service);
                services.AddSingleton(new AuthOptions { Enabled = false });
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/api/india/brokers");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var retired = await client.GetAsync("/api/india/options/connection");
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
        using var invalid = await client.GetAsync("/api/india/brokers/zerodha/callback");
        Assert.Equal("/india/brokers?login=failed", invalid.Headers.Location?.OriginalString);
    }
}
