using System.Net;
using Microsoft.AspNetCore.TestHost;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramSettingsTests
{
    [Fact]
    public async Task OutboxWorkloadCannotBeUsedByOwnerPlannerOrExecutor()
    {
        var users = new Callers();
        await using var app = await StartAsync(users);
        using var client = app.GetTestClient();
        var listenerId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var root = $"{Transport}/outbox";
        var ownerRoot = $"/api/portfolios/{id}/telegram";
        foreach (var (method, path, body, denied) in new (HttpMethod, string, object?, Caller[])[]
        {
            (HttpMethod.Post, $"{root}/claim", new { listenerId, botVersion = 1 }, users.NotTransport),
            (HttpMethod.Post, $"{root}/{id}/begin", new { listenerId, botVersion = 1, leaseId }, users.NotTransport),
            (HttpMethod.Post, $"{root}/{id}/ack", new { listenerId, botVersion = 1, leaseId, outcome = "sent" }, users.NotTransport),
            (HttpMethod.Get, $"{ownerRoot}/deliveries", null, [users.Transport, users.Planner, users.Executor]),
            (HttpMethod.Post, $"{ownerRoot}/test", new { requestId = Guid.NewGuid() }, [users.Transport, users.Planner, users.Executor])
        })
        {
            using var anonymous = await SendAsync(client, null, method, path, body);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            foreach (var caller in denied)
            {
                using var response = await SendAsync(client, caller, method, path, body);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
    }
}
