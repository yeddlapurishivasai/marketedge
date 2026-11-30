using System.Net;
using Microsoft.AspNetCore.TestHost;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramSettingsTests
{
    [Fact]
    public async Task CalendarExtensionRejectsWorkloadAndAnonymousCallersBeforeDatabaseAccess()
    {
        var users = new Callers();
        await using var app = await StartAsync(users);
        using var client = app.GetTestClient();
        var path = $"/api/portfolios/{Guid.NewGuid():D}/calendar";
        foreach (var (method, route, body) in new (HttpMethod, string, object?)[] {
            (HttpMethod.Get, path, null), (HttpMethod.Post, path + "/extend", new { through = "2026-12-31" })
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, null, method, route, body)).StatusCode);
            foreach (var caller in new[] { users.Planner, users.Executor, users.Transport })
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, caller, method, route, body)).StatusCode);
        }
    }
}
