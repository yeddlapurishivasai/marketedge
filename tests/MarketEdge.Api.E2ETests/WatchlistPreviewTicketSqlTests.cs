using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class WatchlistPreviewTicketSqlTests
{
    private static JsonElement Json(object value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [PortfolioSqlFact]
    public async Task ExtraTicketsFundTwoDistinctScopedPreviewsOnlyAndLeaveOriginalStateIntact()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var open = new DateTimeOffset(2019, 6, 3, 3, 45, 0, TimeSpan.Zero);
        fixture.Clock.Now = open.AddHours(18);
        var asOf = DateOnly.FromDateTime(open.Date);
        var target = asOf.AddDays(1);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns(JobType,Market,WeekNumber,Status,StartedAt,CompletedAt) VALUES
                ('stage2_analysis','india','2019-W22','completed','2019-05-31T14:00:00','2019-05-31T14:20:00');
            DECLARE @stage int=SCOPE_IDENTITY();
            INSERT dbo.IndianStageAnalysisResults(RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
            VALUES(@stage,'2019-W22','TICKETNEW','test',1,'test',1);
            INSERT dbo.JobRuns(JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES('scanner','india','2019-W23','completed','2019-06-03T10:00:00','2019-06-03T10:10:00');
            INSERT dbo.IndianTechnicalScannerResults(RunId,ScannerName,ScanDate,Symbol,CreatedAt)
            VALUES(SCOPE_IDENTITY(),'NSE_SETUP','2019-06-03','TICKETNEW','2019-06-03T10:05:00');
            INSERT dbo.JobRuns(JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
            VALUES('stage2_analysis','us','2019-W22','completed','2019-05-31T14:00:00','2019-05-31T14:30:00');
            INSERT dbo.USStageAnalysisResults(RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
            VALUES(SCOPE_IDENTITY(),'2019-W22','TICKETUS','test',1,'test',1);
            """);
        foreach (var market in new[] { "india", "us" })
        {
            var start = market == "india" ? open : open.AddHours(9.75);
            foreach (var day in Enumerable.Range(0, 20).Select(i => start.AddDays(i))
                .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
                db.Add(new PortfolioExchangeSession(market, DateOnly.FromDateTime(day.Date), day, day.AddHours(6.5),
                    "ticket fixture", open.AddDays(-1)));
        }
        await db.SaveChangesAsync();
        var service = new PortfolioService(db, fixture.Clock);
        var source = new SwingPortfolioContextService(db);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var peer = owner with { PrincipalId = Guid.NewGuid() };
        var issuedBy = Guid.NewGuid();
        async Task<PortfolioPlan> Portfolio(string market, bool charged)
        {
            var id = (await service.CreateAsync(owner, new("Ticket fixture", market, 1000, null, "fixture"), default)).Id;
            await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
            await service.SetGrantAsync(owner, id, peer.PrincipalId, new(true, false), default);
            var plan = new PortfolioPlan { PortfolioId = id, Id = Guid.NewGuid(), TargetSession = target, AsOfSession = asOf,
                ProfileVersion = 1, Active = true, SnapshotId = "legacy/final", SourceDigest = "legacy", At = fixture.Clock.Now };
            db.Add(plan);
            if (charged) db.Add(new WatchlistBudgetReservation(id, target, "legacy-paid", planner.PrincipalId, fixture.Clock.Now, 150_000));
            await db.SaveChangesAsync();
            return plan;
        }
        var india = await Portfolio("india", true);
        var us = await Portfolio("us", true);
        var unspent = await Portfolio("india", false);
        var id = india.PortfolioId;
        var wait = new PortfolioWatchItem { Id = Guid.NewGuid(), PortfolioId = id, PlanId = india.Id, Ticker = "WAIT",
            Rank = 1, Confidence = 80, Trigger = 101, Stop = 95, MaxEntry = 102, MaxQuantity = 1, FirstSession = target,
            LastSession = target.AddDays(7), SetupKey = "old-setup", Reason = "legacy" };
        db.Add(wait);
        db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = id, Ticker = "HELD", Origin = "agent",
            Quantity = 1, Entry = 100, EntryCost = 100, OpenedAt = fixture.Clock.Now });
        await db.SaveChangesAsync();
        WatchlistPreviewTestTicket Ticket(PortfolioPlan plan, DateOnly day, int slot) =>
            new(Guid.NewGuid(), plan.PortfolioId, day, plan.Id, slot, fixture.Clock.Now, issuedBy);
        Task<object> Screen(PortfolioPlan plan, PortfolioActor actor) =>
            service.PreviewScreenAsync(actor, plan.PortfolioId, source, default);
        async Task<string> Snapshot(PortfolioPlan plan, PortfolioActor actor) =>
            Json(await Screen(plan, actor)).GetProperty("snapshotId").GetString()!;
        Task<WatchlistBudgetPermit> Reserve(string s, PortfolioActor actor, PortfolioPlan plan, DateOnly day) =>
            service.ReservePreviewBudgetAsync(actor, plan.PortfolioId, new(s, day), source, default);
        Task<object> Detail(string s, PortfolioActor actor, params string[] tickers) =>
            service.PreviewFinalistsAsync(actor, id, new(s, tickers), source, default);
        static async Task Conflict(Func<Task> action) => Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);
        async Task<string> TradingState() => Json(new
        {
            Portfolio = await db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == id),
            Plans = await db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.PortfolioId == id).ToListAsync(),
            Watch = await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(p => p.Id == wait.Id),
            Position = await db.Set<PortfolioPosition>().AsNoTracking().SingleAsync(p => p.PortfolioId == id),
            Reservation = await db.Set<WatchlistBudgetReservation>().AsNoTracking().SingleAsync(r => r.PortfolioId == id),
            Receipt = Json(await service.PlanningScreenAsync(planner, id, source, default)).GetProperty("acceptedPlan")
        }).GetRawText();
        var before = await TradingState();
        Assert.False(Json(await service.PlanningScreenAsync(planner, id, source, default)).TryGetProperty("testMaxMicroUsd", out _));
        await Conflict(() => Screen(india, planner)); // no extra attempts by default
        var later = Ticket(india, target.AddDays(1), 1);
        db.Add(later);
        await db.SaveChangesAsync();
        await Conflict(() => Screen(india, planner));

        var one = Ticket(india, target, 1);
        var two = Ticket(india, target, 2);
        var other = Ticket(unspent, target, 1);
        db.AddRange(two, one, other);
        await db.SaveChangesAsync();
        var ordinaryScreen = Json(await Screen(unspent, planner));
        Assert.False(ordinaryScreen.TryGetProperty("testMaxMicroUsd", out _));
        var ordinary = ordinaryScreen.GetProperty("snapshotId").GetString()!;
        Assert.Equal(150_000, (await Reserve(ordinary, planner, unspent, target)).MaxMicroUsd);
        Assert.Null((await db.Set<WatchlistPreviewTestTicket>().AsNoTracking().SingleAsync(t => t.Id == other.Id)).ConsumedAt);
        Assert.Equal(ordinary, (await db.Set<WatchlistBudgetReservation>().SingleAsync(r => r.PortfolioId == unspent.PortfolioId)).SnapshotId);
        await Conflict(() => Screen(us, planner));

        // The source is still available but contains no fresh eligible symbols. An empty preview costs nothing.
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianStageAnalysisResults SET IsStage2=0 WHERE Symbol='TICKETNEW'");
        var empty = await Snapshot(india, planner);
        Assert.Empty(Json(await Detail(empty, planner)).GetProperty("candidates").EnumerateArray());
        await Conflict(() => Reserve(empty, planner, india, target));
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianStageAnalysisResults SET IsStage2=1 WHERE Symbol='TICKETNEW'");
        await Conflict(() => Reserve(empty, planner, india, target));
        var funded = Json(await Screen(india, planner));
        Assert.Equal(200_000, funded.GetProperty("testMaxMicroUsd").GetInt32());
        var first = funded.GetProperty("snapshotId").GetString()!;
        await Conflict(() => Detail(first, planner, "TICKETNEW"));
        Assert.NotEqual(first, await Snapshot(india, peer));
        await Conflict(() => Reserve(first, peer, india, target));
        await Conflict(() => Reserve(first, planner, us, target));
        await Conflict(() => Reserve(first, planner, india, target.AddDays(1)));
        await Conflict(() => service.ReserveWatchlistBudgetAsync(planner, id, new(first, target), source, default));
        await Conflict(() => service.SubmitFinalistsAsync(planner, id, new(first, [], new(first, id, target, [])), source, default));
        Assert.False(await db.Set<WatchlistPreviewTestTicket>().AnyAsync(t => t.PortfolioId == id && t.ConsumedAt != null));

        async Task<int> ConcurrentReserve()
        {
            await using var scoped = fixture.Open();
            try
            {
                var permit = await new PortfolioService(scoped, fixture.Clock).ReservePreviewBudgetAsync(planner, id,
                    new(first, target), new SwingPortfolioContextService(scoped), default);
                Assert.True(permit.Reserved);
                Assert.Equal(200_000, permit.MaxMicroUsd);
                return 200;
            }
            catch (PortfolioError error) { return error.Status; }
        }
        var race = await Task.WhenAll(ConcurrentReserve(), ConcurrentReserve(), ConcurrentReserve());
        Assert.Equal(new[] { 200, 409, 409 }, race.Order().ToArray());
        await Conflict(() => Reserve(first, planner, india, target)); // ambiguous/lost response cannot advance to slot 2
        var unused = await db.Set<WatchlistPreviewTestTicket>().AsNoTracking().SingleAsync(t => t.Id == two.Id);
        Assert.Null(unused.ConsumedAt);
        var second = await Snapshot(india, planner);
        Assert.NotEqual(first, second);
        Assert.Equal(first, Json(await Detail(first, planner, "TICKETNEW")).GetProperty("snapshotId").GetString());
        await Conflict(() => Detail(first, peer, "TICKETNEW"));
        await Conflict(() => Detail(second, planner, "TICKETNEW"));
        await Conflict(() => service.PlanningFinalistsAsync(planner, id, new(first, []), source, default));
        var secondPermit = await Reserve(second, planner, india, target);
        Assert.Equal(second, secondPermit.SnapshotId);
        Assert.Equal(200_000, secondPermit.MaxMicroUsd);
        await Conflict(() => Screen(india, planner));
        foreach (var s in new[] { first, second })
        {
            var detailed = Json(await Detail(s, planner, "TICKETNEW"));
            Assert.False(detailed.TryGetProperty("testMaxMicroUsd", out _));
            Assert.Equal("TICKETNEW", Assert.Single(detailed.GetProperty("candidates").EnumerateArray())
                .GetProperty("ticker").GetString());
            await Conflict(() => Reserve(s, planner, india, target));
            await Conflict(() => service.SubmitFinalistsAsync(planner, id, new(s, [], new(s, id, target, [])), source, default));
        }
        var spent = await db.Set<WatchlistPreviewTestTicket>().AsNoTracking().Where(t => t.PortfolioId == id && t.ConsumedAt != null)
            .OrderBy(t => t.Slot).ToArrayAsync();
        Assert.Equal(new[] { one.Id, two.Id }, spent.Select(t => t.Id));
        Assert.Equal(new[] { first, second }, spent.Select(t => t.SnapshotId));
        Assert.All(spent, t => Assert.Equal(planner.PrincipalId, t.ConsumedBy));
        Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == id && a.Kind == "preview_test_ticket_consumed"));
        Assert.Equal(before, await TradingState());
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianStageAnalysisResults SET RSScore=42 WHERE Symbol='TICKETNEW'");
        await Conflict(() => Detail(second, planner, "TICKETNEW"));
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianStageAnalysisResults SET RSScore=NULL WHERE Symbol='TICKETNEW'");
        india.Active = false;
        await db.SaveChangesAsync();
        var replacement = new PortfolioPlan { Id = Guid.NewGuid(), PortfolioId = id, TargetSession = target, AsOfSession = asOf,
            ProfileVersion = 1, SnapshotId = "legacy-replacement", SourceDigest = "legacy", At = fixture.Clock.Now, Active = true };
        db.Add(replacement);
        await db.SaveChangesAsync();
        await Conflict(() => Detail(first, planner, "TICKETNEW"));
        await Conflict(() => Screen(replacement, planner));
    }
}
