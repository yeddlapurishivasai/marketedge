using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioStrategySqlTests
{
    [PortfolioSqlFact]
    public async Task CreationPreservesTheStrategyWithoutGrantingAgentAccess()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var agent = owner with { PrincipalId = Guid.NewGuid() };
        var request = new PortfolioCreateRequest("Paper", "india", 100_000m, null, "configured-model");
        foreach (var strategy in new string?[] { null, "long_swing", "long_intraday", "short_intraday", "index_derivatives_intraday" })
        {
            var portfolio = await service.CreateAsync(owner, request with { Strategy = strategy }, default);
            Assert.Equal(strategy ?? "long_swing", portfolio.Strategy);
            var denied = await Assert.ThrowsAsync<PortfolioError>(() => service.AgentStateAsync(agent, portfolio.Id, default));
            Assert.Equal(404, denied.Status);
        }
        var invalid = await Assert.ThrowsAsync<PortfolioError>(() => service.CreateAsync(owner, request with { Strategy = "unknown" }, default));
        Assert.Equal(400, invalid.Status);
    }

    [PortfolioSqlFact]
    public async Task OwnerAllocationMaximumIsPersistedAndBounded()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var request = new PortfolioCreateRequest("Paper", "india", 100_000m, null, "configured-model");

        var portfolio = await service.CreateAsync(owner, request with { MaxPositionAllocationPct = 5 }, default);
        Assert.Equal(5, portfolio.MaxPositionAllocationPct);

        var updated = await service.SettingsAsync(owner, portfolio.Id,
            new PortfolioSettingsRequest(portfolio.Name, portfolio.Instructions, portfolio.ModelAlias,
                portfolio.Revision, 20), default);
        Assert.Equal(20, updated.MaxPositionAllocationPct);

        var invalid = await Assert.ThrowsAsync<PortfolioError>(() => service.SettingsAsync(owner, portfolio.Id,
            new PortfolioSettingsRequest(portfolio.Name, portfolio.Instructions, portfolio.ModelAlias,
                updated.Revision, 21), default));
        Assert.Equal(400, invalid.Status);
    }
}
