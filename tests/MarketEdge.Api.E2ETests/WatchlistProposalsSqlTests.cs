using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class WatchlistProposalsSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Web);
    private static async Task Reject(int status, Func<Task> action) =>
        Assert.Equal(status, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);

    [PortfolioSqlFact]
    public async Task FundedProposalsMergeAtomicallyWithoutReplacingCupidOrReplayingItsPublication()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var open = new DateTimeOffset(2015, 6, 1, 3, 45, 0, TimeSpan.Zero);
        fixture.Clock.Now = open.AddHours(9);
        var asOf = DateOnly.FromDateTime(open.Date);
        var target = asOf.AddDays(1);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns(JobType,Market,WeekNumber,Status,StartedAt,CompletedAt) VALUES
                ('stage2_analysis','india','2015-W22','completed','2015-05-29T14:00:00','2015-05-29T14:10:00');
            DECLARE @stage int=SCOPE_IDENTITY();
            INSERT dbo.IndianTickers(Ticker,Exchange) VALUES ('CUPID','NSE'),('MANKIND','NSE'),('PREVIEWNEXT','NSE'),('PREVIEWOTHER','NSE');
            INSERT dbo.IndianStageAnalysisResults(RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
                SELECT @stage,'2015-W22',Ticker,'Fixture',1,'Fixture',1 FROM dbo.IndianTickers
                WHERE Ticker IN ('CUPID','MANKIND','PREVIEWNEXT','PREVIEWOTHER');
            INSERT dbo.JobRuns(JobType,Market,WeekNumber,Status,StartedAt,CompletedAt)
                VALUES ('scanner','india','2015-W23','completed','2015-06-01T10:05:00','2015-06-01T10:10:00');
            DECLARE @scan int=SCOPE_IDENTITY();
            INSERT dbo.IndianTechnicalScannerResults(RunId,ScannerName,ScanDate,Symbol,CreatedAt)
                SELECT @scan,'NSE_SETUP','2015-06-01',Ticker,'2015-06-01T10:06:00' FROM dbo.IndianTickers
                WHERE Ticker IN ('CUPID','MANKIND','PREVIEWNEXT','PREVIEWOTHER');
            INSERT dbo.IndianBars1D(Ticker,BarDate,[Open],High,Low,[Close],Volume)
                SELECT Ticker, BarDate,100,103,IIF(BarDate='20150528',90,98),101,10000
                FROM dbo.IndianTickers CROSS JOIN (VALUES('20150526'),('20150527'),('20150528'),('20150529'),('20150601')) d(BarDate)
                WHERE Ticker IN ('CUPID','MANKIND','PREVIEWNEXT','PREVIEWOTHER');
            """);
        var sessions = Enumerable.Range(0, 20).Select(i => open.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(11).ToArray();
        db.AddRange(sessions.Select(d => new PortfolioExchangeSession("india", DateOnly.FromDateTime(d.Date),
            d, d.AddHours(6.25), "proposal fixture", open.AddDays(-1))));
        await db.SaveChangesAsync();
        var service = new PortfolioService(db, fixture.Clock);
        var source = new SwingPortfolioContextService(db);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var other = owner with { PrincipalId = Guid.NewGuid() };
        var id = (await service.CreateAsync(owner, new("Additive", "india", 10000, null, "fixture"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
        await service.SetGrantAsync(owner, id, other.PrincipalId, new(true, false), default);
        var plan = new PortfolioPlan { Id = Guid.NewGuid(), PortfolioId = id, TargetSession = target, AsOfSession = asOf,
            ProfileVersion = 1, At = fixture.Clock.Now, Active = true, SnapshotId = "legacy/final", SourceDigest = "legacy" };
        var cupid = new PortfolioWatchItem { Id = Guid.NewGuid(), PortfolioId = id, PlanId = plan.Id, Ticker = "CUPID", Rank = 3,
            Trigger = 105, MaxEntry = 107, Stop = 95, MaxQuantity = 4, Confidence = 80, Reason = "Original reason",
            SetupKey = "original", FirstSession = target, LastSession = target.AddDays(5) };
        db.AddRange(plan, cupid, new PortfolioPlanSelection(id, plan.Id, "CUPID", 3, 80, cupid.Reason, "legacy",
            95, 105, 107, 4), new SwingEntryThesis(id, plan.Id, "CUPID", cupid.Id, "Original setup", "Original confirmation",
            "Original invalidation", "Original priority", null, null));
        await db.SaveChangesAsync();
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, owner, id);
        var initial = Json(await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(i => i.Id == cupid.Id));
        string[] names = ["MANKIND", "PREVIEWNEXT", "PREVIEWOTHER"];
        PortfolioPick Pick(string t) => new(t, 80, "Narrow base", 101, 103, "swing-low/v1:2015-05-28:2015-06-01", 4,
            new("Tight contraction", "Break the trigger", "Close under the pivot", "Nearest to the base"));
        PlanningFinalistSelectionRequest Request(string s, decimal trigger) => new(s, names,
            new(s, id, target, names.Select(t => Pick(t) with { Trigger = trigger }).ToArray()));
        async Task<string> Snapshot() => JsonSerializer.SerializeToElement(await service.PreviewScreenAsync(planner, id, source, default), Web)
            .GetProperty("snapshotId").GetString()!;
        Task<SavedWatchlistProposal> Save(PlanningFinalistSelectionRequest r) =>
            service.SaveWatchlistPreviewAsync(planner, id, r, source, default);
        async Task<WatchlistPromotionReceipt> Add(PortfolioActor actor, Guid scope, Guid proposalId, params string[] pick)
        {
            await using var scoped = fixture.Open();
            return await new PortfolioService(scoped, fixture.Clock).ApproveWatchlistPreviewAsync(actor, scope, proposalId,
                new(pick), new SwingPortfolioContextService(scoped), default);
        }

        var first = await Snapshot();
        var request = Request(first, 101);
        await Reject(409, () => Save(request)); // preview read or historic chat text cannot authorize storage
        await service.ReservePreviewBudgetAsync(planner, id, new(first, target), source, default);
        await Reject(400, () => Save(request with { Selection = request.Selection! with { Watchlist = [Pick("CUPID")] } }));
        await Reject(400, () => Save(request with { Selection = request.Selection! with {
            Watchlist = [Pick("MANKIND") with { StopEvidenceId = "not-a-confirmed-stop" }] } }));
        var a = await Save(request);
        Assert.False(a.Published);
        Assert.Equal(names, a.Tickers);
        Assert.Equal(Json(a), Json(await Save(request)));
        await Reject(409, () => Save(Request(first, 102)));
        Assert.Single(await db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == id).ToListAsync());
        db.Add(new WatchlistPreviewTestTicket(Guid.NewGuid(), id, target, plan.Id, 1, fixture.Clock.Now, Guid.NewGuid()));
        await db.SaveChangesAsync();
        var second = await Snapshot();
        Assert.NotEqual(first, second);
        await service.ReservePreviewBudgetAsync(planner, id, new(second, target), source, default);
        var b = await Save(Request(second, 102));
        await Reject(404, () => Add(other, id, a.ProposalId, "MANKIND"));
        await Reject(404, () => Add(planner with { TenantId = Guid.NewGuid() }, id, a.ProposalId, "MANKIND"));
        await Reject(404, () => Add(planner, Guid.NewGuid(), a.ProposalId, "MANKIND"));
        await Reject(404, () => Add(planner, id, Guid.NewGuid(), "MANKIND"));
        await Reject(400, () => Add(planner, id, a.ProposalId, "CUPID"));
        await Reject(400, () => Add(planner, id, a.ProposalId, "MANKIND", "MANKIND"));
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianBars1D SET [Low]=91 WHERE Ticker='MANKIND' AND BarDate='20150528'");
        await Reject(409, () => Add(planner, id, a.ProposalId, "MANKIND", "PREVIEWNEXT"));
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.IndianBars1D SET [Low]=90 WHERE Ticker='MANKIND' AND BarDate='20150528'");

        // Independent portfolios, same session/evidence. Saving an analysis doesn't entitle it to occupy a slot.
        foreach (var guard in new[] { "cash", "risk", "queue", "held", "accepted_plan" })
        {
            var limited = (await service.CreateAsync(owner, new("Approval guard", "india", guard switch {
                "cash" => 10, "risk" => 200, _ => 10000 }, null, "fixture"), default)).Id;
            await service.SetGrantAsync(owner, limited, planner.PrincipalId, new(true, false), default);
            var parent = new PortfolioPlan { Id = Guid.NewGuid(), PortfolioId = limited, TargetSession = target,
                AsOfSession = asOf, ProfileVersion = 1, At = fixture.Clock.Now, Active = true,
                SnapshotId = "legacy/final", SourceDigest = "legacy" };
            db.Add(parent);
            if (guard == "queue")
                for (int i = 1; i <= 30; i++) db.Add(new PortfolioWatchItem { Id = Guid.NewGuid(), PortfolioId = limited,
                    PlanId = parent.Id, Ticker = $"WAIT{i}", Rank = i, Trigger = 101, MaxEntry = 103, Stop = 90, MaxQuantity = 4,
                    Confidence = 80, Reason = "Waiting", SetupKey = $"original{i}", FirstSession = target, LastSession = target });
            await db.SaveChangesAsync();
            var snap = JsonSerializer.SerializeToElement(await service.PreviewScreenAsync(planner, limited, source, default), Web)
                .GetProperty("snapshotId").GetString()!;
            await service.ReservePreviewBudgetAsync(planner, limited, new(snap, target), source, default);
            var proposal = await service.SaveWatchlistPreviewAsync(planner, limited,
                new(snap, names, new(snap, limited, target, [Pick("MANKIND"), Pick("PREVIEWNEXT")])), source, default);
            if (guard == "held")
                db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = limited, Ticker = "PREVIEWNEXT", Origin = "agent",
                    Quantity = 1, Entry = 100, EntryCost = 100, MarkAt = fixture.Clock.Now, LastPrice = 100, OpenedAt = fixture.Clock.Now });
            if (guard == "accepted_plan") parent.Active = false;
            await db.SaveChangesAsync();
            await Reject(409, () => Add(planner, limited, proposal.ProposalId, "MANKIND", "PREVIEWNEXT"));
            Assert.False(await db.Set<WatchlistPromotion>().AnyAsync(p => p.PortfolioId == limited));
            Assert.False(await db.Set<PortfolioWatchItem>().AnyAsync(p => p.PortfolioId == limited && p.Ticker == "MANKIND"));
        }

        // Distinct funded snapshots have different entry terms. Only one transaction can append MANKIND.
        var race = await Task.WhenAll(Add(planner, id, a.ProposalId, "MANKIND"), Add(planner, id, b.ProposalId, "MANKIND"));
        var winner = Assert.Single(race, r => r.Added.Count > 0);
        Assert.Equal(["MANKIND"], winner.Added);
        Assert.Equal(["CUPID"], winner.AlreadyWaiting);
        Assert.Equal(["CUPID", "MANKIND"], winner.ResultingWatchlist);
        Assert.Equal(Json(winner), Json(await Add(planner, id, winner.ProposalId, "MANKIND")));
        var loser = Assert.Single(race, r => r.Added.Count == 0);
        var partial = await Add(planner, id, loser.ProposalId, "PREVIEWNEXT", "MANKIND");
        Assert.Equal(["PREVIEWNEXT"], partial.Added);
        Assert.Equal(["CUPID", "MANKIND"], partial.AlreadyWaiting);
        Assert.Equal(Json(partial), Json(await Add(planner, id, loser.ProposalId, "MANKIND", "PREVIEWNEXT")));
        var rows = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Rank).ToArrayAsync();
        Assert.Equal(initial, Json(rows[0]));
        Assert.Equal((4, winner.ProposalId == a.ProposalId ? 101m : 102m, a.LastAllowedSession),
            (rows[1].Rank, rows[1].Trigger, rows[1].LastSession));
        Assert.Equal((5, "PREVIEWNEXT"), (rows[2].Rank, rows[2].Ticker));
        Assert.Equal("Original setup", (await db.Set<SwingEntryThesis>().AsNoTracking().SingleAsync(t =>
            t.PlanId == plan.Id && t.Ticker == "CUPID")).Setup);
        var originalReceipt = JsonSerializer.SerializeToElement(await service.PlanningScreenAsync(planner, id, source, default), Web);
        Assert.Equal("CUPID", Assert.Single(originalReceipt.GetProperty("acceptedPlan").GetProperty("tickers").EnumerateArray()).GetString());
        Assert.Equal(2, await db.Set<WatchlistPromotion>().CountAsync(p => p.PortfolioId == id));
        var notices = await db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == id).ToArrayAsync();
        Assert.Equal(2, notices.Length);
        Assert.All(notices, n => { Assert.Equal("addition", n.Kind); Assert.Equal("pending", n.Status); });
        Assert.Contains("Added: MANKIND.", Assert.Single(notices, n => n.ReceiptId == winner.ReceiptId).Message);
        Assert.Contains("Added: PREVIEWNEXT.", Assert.Single(notices, n => n.ReceiptId == partial.ReceiptId).Message);
        Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(p => p.PortfolioId == id && p.Kind == "watchlist_added"));
        Assert.Equal(1, await db.Set<WatchlistBudgetReservation>().CountAsync(p => p.PortfolioId == id));
        Assert.Equal(1, await db.Set<WatchlistPreviewTestTicket>().CountAsync(p => p.PortfolioId == id && p.ConsumedAt != null));
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(p => p.PortfolioId == id));

        db.ChangeTracker.Clear();
        await service.RemoveItemAsync(owner, id, rows[1].Id, default);
        await Reject(409, () => Add(planner, id, a.ProposalId, "MANKIND", "PREVIEWOTHER"));
        Assert.Equal(Json(winner), Json(await Add(planner, id, winner.ProposalId, "MANKIND"))); // historical, no revival
        Assert.Equal("removed", (await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(i => i.Id == rows[1].Id)).Status);
        Assert.False(await db.Set<PortfolioWatchItem>().AnyAsync(i => i.PortfolioId == id && i.Ticker == "PREVIEWOTHER"));
        fixture.Clock.Now = sessions[1];
        await Reject(409, () => Add(planner, id, a.ProposalId, "PREVIEWOTHER"));
    }
}
