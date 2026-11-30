using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class WatchlistForcePreviewSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Web);
    private static async Task Status(int expected, Func<Task> action) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);

    [PortfolioSqlFact]
    public async Task ManualPreviewOfLegacyPlanHasFreshScopedEvidenceButCannotPublishOrBuyAnotherBudget()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var open = new DateTimeOffset(2020, 6, 1, 13, 30, 0, TimeSpan.Zero);
        fixture.Clock.Now = open.AddHours(7);
        var asOf = DateOnly.FromDateTime(open.Date);
        var target = asOf.AddDays(1);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns (JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES ('stage2_analysis','us','2020-W22','completed','2020-05-29T15:00:00','2020-05-29T15:20:00');
            DECLARE @stage int=SCOPE_IDENTITY();
            INSERT dbo.USStageAnalysisResults (RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
            SELECT @stage,'2020-W22',t,'Preview test',1,'Test',1 FROM (VALUES
                ('PVIEWWAIT'),('PVIEWHELD'),('PVIEWUSED'),('PVIEWNEW')) tickers(t);
            INSERT dbo.JobRuns (JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES ('scanner','us','2020-W23','completed','2020-06-01T20:01:00','2020-06-01T20:10:00');
            DECLARE @scan int=SCOPE_IDENTITY();
            INSERT dbo.USTechnicalScannerResults (RunId,ScannerName,ScanDate,Symbol,CreatedAt)
            SELECT @scan,'US_SETUP','2020-06-01',Symbol,'2020-06-01T20:05:00'
                FROM dbo.USStageAnalysisResults WHERE RunId=@stage AND Symbol<>'PVIEWNEW';
            """);
        foreach (var day in Enumerable.Range(0, 20).Select(i => open.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
            db.Add(new PortfolioExchangeSession("us", DateOnly.FromDateTime(day.Date), day, day.AddHours(6.5),
                "preview fixture", open.AddDays(-2)));
        await db.SaveChangesAsync();
        var service = new PortfolioService(db, fixture.Clock);
        var source = new SwingPortfolioContextService(db);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        async Task<Guid> Portfolio()
        {
            var id = (await service.CreateAsync(owner, new("Preview fixture", "us", 10000, null, "fixture"), default)).Id;
            await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
            return id;
        }
        var id = await Portfolio();
        Task<object> Normal() => service.PlanningScreenAsync(planner, id, source, default);
        Task<object> Screen() => service.PreviewScreenAsync(planner, id, source, default);
        Task<object> Finalists(string snapshot, params string[] tickers) =>
            service.PreviewFinalistsAsync(planner, id, new(snapshot, tickers), source, default);
        Task<WatchlistBudgetPermit> Reserve(string snapshot) =>
            service.ReservePreviewBudgetAsync(planner, id, new(snapshot, target), source, default);
        await Status(409, Screen);
        await Status(409, () => Reserve("unknown"));
        await Status(409, () => Finalists("unknown"));
        await Status(404, () => service.PreviewScreenAsync(owner, id, source, default));
        await Status(404, () => service.PreviewFinalistsAsync(owner, id, new("unknown", []), source, default));
        await Status(404, () => service.ReservePreviewBudgetAsync(owner, id, new("unknown", target), source, default));
        var normalEligible = Json(await Normal());
        Assert.False(normalEligible.TryGetProperty("preview", out _));
        Assert.False(normalEligible.TryGetProperty("acceptedPlanId", out _));

        var plan = new PortfolioPlan
        {
            Id = Guid.NewGuid(), PortfolioId = id, TargetSession = target, AsOfSession = asOf, SnapshotId = "legacy/final",
            SourceDigest = "legacy-source", ProfileVersion = 1, At = fixture.Clock.Now, Active = true
        };
        db.Add(plan);
        await db.SaveChangesAsync();
        foreach (var (ticker, status, rank) in new[] { ("PVIEWWAIT", "active", 1), ("PVIEWUSED", "invalidated", 2) })
        {
            // Both have neither a confirmed low nor a near pivot in the fixture, matching this historical setup.
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ticker}//")));
            db.Add(new PortfolioWatchItem { Id = Guid.NewGuid(), PortfolioId = id, PlanId = plan.Id, Ticker = ticker,
                Rank = rank, Status = status, Confidence = 80, Trigger = 101, Stop = 95, MaxEntry = 102, MaxQuantity = 1,
                FirstSession = target, LastSession = target.AddDays(8), SetupKey = key, Reason = "Legacy selection" });
            db.Add(new PortfolioPlanSelection(id, plan.Id, ticker, rank, 80, "Legacy selection", "legacy-stop", 95, 101, 102, 1));
        }
        db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = id, Ticker = "PVIEWHELD",
            Origin = "agent", Quantity = 1, Entry = 100, EntryCost = 100, OpenedAt = fixture.Clock.Now });
        await db.SaveChangesAsync();
        var receipt = Json(await Normal()).GetProperty("acceptedPlan").GetRawText();
        var empty = Json(await Screen());
        Assert.True(empty.GetProperty("preview").GetBoolean());
        Assert.Equal(plan.Id, empty.GetProperty("acceptedPlanId").GetGuid());
        Assert.False(empty.TryGetProperty("acceptedPlan", out _));
        Assert.Equal(0, empty.GetProperty("eligibleCount").GetInt32());
        var emptySnapshot = empty.GetProperty("snapshotId").GetString()!;
        Assert.Empty(Json(await Finalists(emptySnapshot)).GetProperty("candidates").EnumerateArray());
        await Status(409, () => Reserve(emptySnapshot));
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == id));

        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.USTechnicalScannerResults (RunId,ScannerName,ScanDate,Symbol,CreatedAt)
                SELECT RunId,ScannerName,ScanDate,'PVIEWNEW',CreatedAt FROM dbo.USTechnicalScannerResults
                WHERE Symbol='PVIEWWAIT' AND ScanDate='2020-06-01';
            """);
        var current = Json(await Screen());
        Assert.Equal("PVIEWNEW", Assert.Single(current.GetProperty("candidates").EnumerateArray()).GetProperty("ticker").GetString());
        var snapshot = current.GetProperty("snapshotId").GetString()!;
        await Status(409, () => Reserve(emptySnapshot)); // evidence changed
        await Status(409, () => Finalists(emptySnapshot));
        await Status(409, () => Finalists(snapshot, "PVIEWNEW")); // nonempty reads require a permit
        var normalSnapshot = Json(await Normal()).GetProperty("snapshotId").GetString()!;
        Assert.NotEqual(normalSnapshot, snapshot);
        await Status(409, () => Reserve(normalSnapshot));
        await Status(409, () => service.SubmitFinalistsAsync(planner, id, new(snapshot, [], new(snapshot, id, target, [])), source, default));
        await Status(409, () => service.PlanningFinalistsAsync(planner, id, new(snapshot, []), source, default));
        var before = await State();
        foreach (var t in new[] { "PVIEWWAIT", "PVIEWUSED", "PVIEWHELD" }) await Status(400, () => Finalists(snapshot, t));
        var permit = await Reserve(snapshot);
        Assert.Equal(150_000, permit.MaxMicroUsd);
        await Status(409, () => Reserve(snapshot));
        await Status(409, Screen);
        await Status(409, () => service.ReserveWatchlistBudgetAsync(planner, id, new(snapshot, target), source, default));
        var context = Json(await Finalists(snapshot, "PVIEWNEW"));
        Assert.Equal(snapshot, context.GetProperty("snapshotId").GetString());
        Assert.Equal("PVIEWNEW", Assert.Single(context.GetProperty("candidates").EnumerateArray()).GetProperty("ticker").GetString());
        foreach (var field in new[] { "preview", "acceptedPlanId", "acceptedPlan", "currentWatchlist" })
            Assert.False(context.TryGetProperty(field, out _));
        Assert.Equal(receipt, Json(await Normal()).GetProperty("acceptedPlan").GetRawText());
        Assert.Equal(before, await State());
        var audit = await db.Set<PortfolioActivity>().SingleAsync(a => a.PortfolioId == id && a.Kind == "watchlist_budget_reserved");
        Assert.Contains(plan.Id.ToString("D"), audit.Detail);
        async Task<string> State() => Json(new
        {
            Portfolio = await db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == id),
            Plans = await db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.PortfolioId == id).ToListAsync(),
            Watch = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(p => p.PortfolioId == id).OrderBy(p => p.Rank).ToListAsync(),
            Positions = await db.Set<PortfolioPosition>().AsNoTracking().Where(p => p.PortfolioId == id).ToListAsync(),
            OtherAuditCount = await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == id && a.Kind != "watchlist_budget_reserved")
        }).GetRawText();

        // Even if the source stays identical, neither a different accepted ID nor a revision bump may reuse the permit.
        plan.Active = false;
        await db.SaveChangesAsync();
        var replacement = new PortfolioPlan { Id = Guid.NewGuid(), PortfolioId = id, TargetSession = target,
            AsOfSession = asOf, SnapshotId = "other", SourceDigest = "other", ProfileVersion = 1, At = fixture.Clock.Now, Active = true };
        db.Add(replacement);
        await db.SaveChangesAsync();
        await Status(409, () => Finalists(snapshot, "PVIEWNEW"));
        db.Remove(replacement);
        await db.SaveChangesAsync();
        plan.Active = true;
        await db.SaveChangesAsync();
        await service.AdjustAsync(owner, id, new(1, Guid.NewGuid(), null), default);
        await Status(409, () => Finalists(snapshot, "PVIEWNEW"));

        // The inverse also fails closed: a normal paid run used the same portfolio/target reservation.
        var paid = await Portfolio();
        var fresh = Json(await service.PlanningScreenAsync(planner, paid, source, default)).GetProperty("snapshotId").GetString()!;
        await service.ReserveWatchlistBudgetAsync(planner, paid, new(fresh, target), source, default);
        await service.SubmitFinalistsAsync(planner, paid, new(fresh, [], new(fresh, paid, target, [])), source, default);
        await Status(409, () => service.PreviewScreenAsync(planner, paid, source, default));
        await Status(409, () => service.ReservePreviewBudgetAsync(planner, paid, new(fresh, target), source, default));
    }
}
