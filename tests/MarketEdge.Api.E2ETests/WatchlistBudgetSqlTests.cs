using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class WatchlistBudgetSqlTests
{
    [PortfolioSqlFact]
    public async Task OnlyOneCallerCanReserveTheSessionEvenAcrossManualAndScheduledRuns()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await using var db = fixture.Open();
        var open = new DateTimeOffset(2018, 6, 4, 3, 45, 0, TimeSpan.Zero);
        fixture.Clock.Now = open.AddHours(8);
        var asOf = DateOnly.FromDateTime(open.Date);
        var target = asOf.AddDays(1);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns (JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES ('stage2_analysis','india','2018-W22','completed','2018-06-02T09:00:00','2018-06-02T09:15:00');
            INSERT dbo.IndianStageAnalysisResults (RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
            VALUES (SCOPE_IDENTITY(),'2018-W22','BUDGETCASE','Fixture',1,'Fixture',1);
            INSERT dbo.JobRuns (JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES ('scanner','india','2018-W23','completed','2018-06-04T10:15:00','2018-06-04T10:25:00');
            INSERT dbo.IndianTechnicalScannerResults (RunId,ScannerName,ScanDate,Symbol,CreatedAt)
            VALUES (SCOPE_IDENTITY(),'NSE_SETUP','2018-06-04','BUDGETCASE','2018-06-04T10:22:00');
            """);
        foreach (var day in Enumerable.Range(0, 20).Select(i => open.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
            db.Add(new PortfolioExchangeSession("india", DateOnly.FromDateTime(day.Date), day,
                day.AddHours(6.25), "budget fixture", open.AddDays(-1)));
        await db.SaveChangesAsync();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var service = new PortfolioService(db, fixture.Clock);
        var id = (await service.CreateAsync(owner, new("Budget fixture", "india", 10000m, null, "fixture"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
        var source = new SwingPortfolioContextService(db);
        async Task<WatchlistBudgetRequest> Request(DateOnly? scheduled)
        {
            var ctx = JsonSerializer.SerializeToElement(await service.PlanningScreenAsync(planner, id, source, default, scheduled),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(1, ctx.GetProperty("eligibleCount").GetInt32());
            return new(ctx.GetProperty("snapshotId").GetString()!, target);
        }
        var manual = await Request(null);
        var scheduled = await Request(asOf);
        var denied = await Assert.ThrowsAsync<PortfolioError>(() => service.ReserveWatchlistBudgetAsync(owner, id, manual, source, default));
        Assert.Equal(404, denied.Status);
        var stale = await Assert.ThrowsAsync<PortfolioError>(() => service.ReserveWatchlistBudgetAsync(planner, id, manual with { SnapshotId = "stale" }, source, default));
        Assert.Equal(409, stale.Status);
        async Task<int> Reserve(WatchlistBudgetRequest request, DateOnly? intended)
        {
            await using var scoped = fixture.Open();
            try
            {
                var result = await new PortfolioService(scoped, fixture.Clock).ReserveWatchlistBudgetAsync(planner, id,
                    request, new SwingPortfolioContextService(scoped), default, intended);
                Assert.True(result.Reserved);
                Assert.Equal(150_000, result.MaxMicroUsd);
                return 200;
            }
            catch (PortfolioError error) { return error.Status; }
        }
        var results = await Task.WhenAll(Reserve(manual, null), Reserve(scheduled, asOf));
        Assert.Equal(new[] { 200, 409 }, results.Order().ToArray());
        Assert.Equal(409, await Reserve(manual, null));
        Assert.Equal(manual, await Request(null)); // a reservation is not a portfolio revision or a publication
        Assert.Single(await db.Set<WatchlistBudgetReservation>().Where(r => r.PortfolioId == id).ToListAsync());
        Assert.False(await db.Set<PortfolioPlan>().AnyAsync(r => r.PortfolioId == id));
    }
}
