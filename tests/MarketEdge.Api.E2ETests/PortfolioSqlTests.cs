using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioSqlTests
{
    [PortfolioSqlFact]
    public async Task OpenRiskSumsLossesAtCurrentStopsWithoutOffsettingProfits()
    {
        await using var db = new MarketEdgeDbContext(TestOptions());
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var service = new PortfolioService(db, TimeProvider.System);
        var portfolio = await service.CreateAsync(owner,
            new("Risk Smoke", "india", 5000m, "Fixture instructions.", "fixture-model"), default);
        Assert.Equal(0m, portfolio.TotalOpenRiskAmount);
        var other = await service.CreateAsync(owner,
            new("Other Risk", "us", 1000m, "Fixture instructions.", "fixture-model"), default);
        PortfolioPosition Position(Guid id, string ticker, string status, decimal stop) => new()
        {
            Id = Guid.NewGuid(), PortfolioId = id, Ticker = ticker, Status = status, Quantity = 10,
            Entry = 100m, InitialStop = 90m, CurrentStop = stop, EntryCost = 1001m, OpenedAt = DateTimeOffset.UtcNow
        };
        var trailing = Position(portfolio.Id, "TRAIL", "open", 95m);
        var breakeven = Position(portfolio.Id, "BE", "open", 100m);
        var protectedTrade = Position(portfolio.Id, "PROTECTED", "open", 120m);
        var closed = Position(portfolio.Id, "CLOSED", "closed", 90m);
        var voided = Position(portfolio.Id, "VOID", "voided", 90m);
        db.AddRange(trailing, breakeven, protectedTrade, closed, voided, Position(other.Id, "OTHER", "open", 90m));
        db.Add(new PortfolioCommand { Id = Guid.NewGuid(), PortfolioId = portfolio.Id, PositionId = trailing.Id,
            RequestId = Guid.NewGuid(), At = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var result = (await service.ListAsync(owner, default)).Single(row => row.Id == portfolio.Id);
        Assert.Null(result.Equity); // No mark is required to estimate the loss at a known stop.
        Assert.Equal(101.9m, trailing.InitialRiskAmount);
        Assert.Equal(51.95m, trailing.OpenRiskAmount);
        Assert.Equal(2m, breakeven.OpenRiskAmount);
        Assert.Equal(0m, protectedTrade.OpenRiskAmount);
        Assert.Equal(0m, closed.OpenRiskAmount);
        Assert.Equal(0m, voided.OpenRiskAmount);
        Assert.Equal(53.95m, result.TotalOpenRiskAmount);
    }

    [PortfolioSqlFact]
    public async Task CashAdjustmentsAreIdempotentAndConcurrentWithdrawalsCannotOverspend()
    {
        var options = TestOptions();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = new MarketEdgeDbContext(options);
        var service = new PortfolioService(db, TimeProvider.System);
        var created = await service.CreateAsync(owner,
            new("Smoke Portfolio", "india", 100m, "Fixture instructions.", "fixture-model"), default);
        Assert.Equal("INR", created.Currency);
        Assert.Equal(100m, created.Cash);
        var deposit = new PortfolioCapitalRequest(20m, Guid.NewGuid(), "Fixture deposit.");
        await using (var adjustDb = new MarketEdgeDbContext(options))
        {
            var adjust = new PortfolioService(adjustDb, TimeProvider.System);
            Assert.Equal(120m, (await adjust.AdjustAsync(owner, created.Id, deposit, default)).Cash);
        }
        await using (var retryDb = new MarketEdgeDbContext(options))
            Assert.Equal(120m, (await new PortfolioService(retryDb, TimeProvider.System)
                .AdjustAsync(owner, created.Id, deposit, default)).Cash);

        async Task<bool> Withdraw()
        {
            await using var withdrawalDb = new MarketEdgeDbContext(options);
            try
            {
                var result = await new PortfolioService(withdrawalDb, TimeProvider.System)
                    .AdjustAsync(owner, created.Id, new(-80m, Guid.NewGuid(), null), default);
                Assert.Equal(40m, result.Cash);
                return true;
            }
            catch (PortfolioError error) when (error.Status == 409) { return false; }
        }

        Assert.Single((await Task.WhenAll(Withdraw(), Withdraw())).Where(succeeded => succeeded));
        await using var readDb = new MarketEdgeDbContext(options);
        var read = new PortfolioService(readDb, TimeProvider.System);
        Assert.Equal(40m, Assert.Single(await read.ListAsync(owner, default)).Cash);
        var denied = await Assert.ThrowsAsync<PortfolioError>(() =>
            read.DetailAsync(owner with { PrincipalId = Guid.NewGuid() }, created.Id, default));
        Assert.Equal(404, denied.Status);
    }

    [PortfolioSqlFact]
    public async Task InitialCapitalEditIsAuditedAndBlockedWithOpenPositions()
    {
        var options = TestOptions();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = new MarketEdgeDbContext(options);
        var service = new PortfolioService(db, TimeProvider.System);
        var created = await service.CreateAsync(owner,
            new("Capital Smoke", "us", 100m, "Fixture instructions.", "fixture-model"), default);
        var edit = new PortfolioCapitalRequest(25m, Guid.NewGuid(), null, created.Revision, AdjustInitial: true);
        var updated = await service.AdjustAsync(owner, created.Id, edit, default);
        Assert.Equal(125m, updated.InitialCapital);
        Assert.Equal(125m, updated.ContributedCapital);
        Assert.Equal(125m, updated.Cash);
        Assert.Equal(updated.Revision, (await service.AdjustAsync(owner, created.Id, edit, default)).Revision);
        Assert.Single(await db.Set<PortfolioCashEntry>()
            .Where(x => x.PortfolioId == created.Id && x.Kind == "opening_adjustment").ToListAsync());
        db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = created.Id, Ticker = "ABC",
            Quantity = 1, Entry = 10m, InitialStop = 9m, CurrentStop = 9m, EntryCost = 10m,
            OpenedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var blocked = await Assert.ThrowsAsync<PortfolioError>(() => service.AdjustAsync(owner, created.Id,
            new(10m, Guid.NewGuid(), null, updated.Revision, AdjustInitial: true), default));
        Assert.Equal(409, blocked.Status);
        Assert.Contains("positions are open", blocked.Message);
        var deposit = await service.AdjustAsync(owner, created.Id,
            new(10m, Guid.NewGuid(), null, updated.Revision), default);
        Assert.Equal(125m, deposit.InitialCapital);
        Assert.Equal(135m, deposit.ContributedCapital);
        var withdrawal = await service.AdjustAsync(owner, created.Id,
            new(-5m, Guid.NewGuid(), null, deposit.Revision), default);
        Assert.Equal(125m, withdrawal.InitialCapital);
        Assert.Equal(130m, withdrawal.ContributedCapital);
        Assert.Equal(130m, withdrawal.Cash);
        Assert.Equal(0m, withdrawal.RealizedPnl);
    }

    [PortfolioSqlFact]
    public async Task QueuedCloseRequiresSeparateGrantAndFreshEvidenceAndCommitsOnlyOnce()
    {
        var options = TestOptions();
        var target = new DateOnly(2026, 11, 27);
        var now = new DateTimeOffset(2026, 11, 27, 4, 30, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        Guid portfolioId;
        var positionId = Guid.NewGuid();
        await using (var seed = new MarketEdgeDbContext(options))
        {
            var service = new PortfolioService(seed, clock);
            var portfolio = await service.CreateAsync(owner,
                new("Close Smoke", "india", 500m, "Fixture instructions.", "fixture-model"), default);
            portfolioId = portfolio.Id;
            seed.Add(new PortfolioPosition { Id = positionId, PortfolioId = portfolioId, Ticker = "ABC",
                Quantity = 10, Entry = 10m, InitialStop = 9m, CurrentStop = 9m, EntryCost = 101m, OpenedAt = now.AddDays(-1) });
            seed.Add(new PortfolioCashEntry(Guid.NewGuid(), portfolioId, Guid.NewGuid(), "entry", -101m, now.AddDays(-1), "ABC"));
            if (await seed.Set<PortfolioExchangeSession>().FindAsync("india", target) is null)
                seed.Add(new PortfolioExchangeSession("india", target, now.AddMinutes(-45), now.AddHours(5.5),
                    "synthetic smoke fixture", now.AddDays(-1)));
            await seed.SaveChangesAsync();
        }

        async Task WithService(Func<PortfolioService, MarketEdgeDbContext, Task> action)
        {
            await using var db = new MarketEdgeDbContext(options);
            await action(new PortfolioService(db, clock), db);
        }
        await WithService((service, _) => service.SetGrantAsync(owner, portfolioId, planner.PrincipalId, new(true, false), default));
        await WithService((service, _) => service.SetGrantAsync(owner, portfolioId, executor.PrincipalId, new(false, true), default));
        Guid command = default;
        await WithService(async (service, _) => command = (await service.RequestCloseAsync(
            owner, portfolioId, positionId, Guid.NewGuid(), default)).Id);
        var tick = new PortfolioTickRequest(Guid.NewGuid(), 4, "close",
            [new("ABC", 12m, now.AddSeconds(-20), "zerodha")], command);
        await WithService(async (service, db) =>
        {
            var error = await Assert.ThrowsAsync<PortfolioError>(() => service.ExecuteTickAsync(planner,
                portfolioId, tick, false, new SwingPortfolioContextService(db), default));
            Assert.Equal(404, error.Status);
        });
        await WithService(async (service, db) =>
        {
            var error = await Assert.ThrowsAsync<PortfolioError>(() => service.ExecuteTickAsync(executor,
                portfolioId, tick with { Observations = [new("ABC", 12m, now.AddMinutes(-20), "zerodha")] },
                false, new SwingPortfolioContextService(db), default));
            Assert.Equal(409, error.Status);
        });
        await WithService(async (service, db) => await service.ExecuteTickAsync(executor,
            portfolioId, tick, false, new SwingPortfolioContextService(db), default));
        await WithService(async (service, db) => await service.ExecuteTickAsync(executor,
            portfolioId, tick, false, new SwingPortfolioContextService(db), default));
        await WithService(async (service, db) =>
        {
            Assert.Equal("completed", (await db.Set<PortfolioCommand>().SingleAsync(x => x.Id == command)).Status);
            Assert.Equal("closed", (await db.Set<PortfolioPosition>().SingleAsync(x => x.Id == positionId)).Status);
            Assert.Equal(1, await db.Set<PortfolioFill>().CountAsync(x => x.PositionId == positionId));
            var summary = Assert.Single(await service.ListAsync(owner, default));
            Assert.Equal(518.88m, summary.Cash);
            Assert.Equal(18.88m, summary.RealizedPnl);
        });
    }

    private static DbContextOptions<MarketEdgeDbContext> TestOptions()
    {
        var database = Environment.GetEnvironmentVariable("MARKETEDGE_PORTFOLIO_TEST_DATABASE");
        if (database is null || !database.StartsWith("MarketEdge_PortfolioSmoke_", StringComparison.Ordinal)
            || !database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException("Set MARKETEDGE_PORTFOLIO_TEST_DATABASE to a dedicated local smoke database.");
        return new DbContextOptionsBuilder<MarketEdgeDbContext>()
            .UseSqlServer($"Server=localhost;Database={database};Trusted_Connection=True;TrustServerCertificate=True;").Options;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public sealed class PortfolioSqlFactAttribute : FactAttribute
{
    public PortfolioSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETEDGE_PORTFOLIO_TEST_DATABASE")))
            Skip = "Publish the dacpac to an isolated local database and set MARKETEDGE_PORTFOLIO_TEST_DATABASE.";
    }
}
