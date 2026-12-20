using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioStrategySqlTests
{
    [PortfolioSqlFact]
    public async Task DeveloperProvisioningIsOwnerScopedRepeatableAndDoesNotStartTrading()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var other = owner with { PrincipalId = Guid.NewGuid() };
        var india = await service.CreateAsync(owner, new("India Swing", "india", 100_000, "", null), default);
        var us = await service.CreateAsync(owner, new("US Swing", "us", 1000, "", null), default);
        var unrelated = await service.CreateAsync(other, new("Other", "us", 1000, "", null), default);
        await service.AdjustAsync(owner, india.Id, new(500, Guid.NewGuid(), "deposit"), default);
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Provision-ScalpingPortfolios.sql"));
        Task Provision(Guid usId, bool apply) => db.Database.ExecuteSqlRawAsync(sql,
            new SqlParameter("@IndiaSwingId", india.Id), new SqlParameter("@UsSwingId", usId),
            new SqlParameter("@Apply", apply));

        await Assert.ThrowsAsync<SqlException>(() => Provision(unrelated.Id, true));
        await Provision(us.Id, false);
        Assert.Equal(2, (await service.ListAsync(owner, default)).Length);
        await Provision(us.Id, true);
        await Provision(us.Id, true);
        var books = await service.ListAsync(owner, default);
        Assert.Equal(4, books.Length);
        Assert.Single(await service.ListAsync(other, default));
        Assert.Equal(100_500, Assert.Single(books, b => b.Id == india.Id).Cash);
        foreach (var market in new[] { "india", "us" })
        {
            var board = await service.MonitorAsync(owner, market, default);
            Assert.Equal(2, board.Portfolios.Length);
            var scalp = Assert.Single(board.Portfolios, p => p.Strategy == "intraday_options_scalping");
            Assert.Null((await service.ScalpingAsync(owner, scalp.Id, default)).Settings);
            var cash = await db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == scalp.Id).ToArrayAsync();
            if (market == "india") Assert.Equal(100_000m, Assert.Single(cash).Amount);
            else Assert.Empty(cash);
        }
    }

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
