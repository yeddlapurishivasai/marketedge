using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed partial class SwingPortfolioPaperFlowSqlTests
{
    private static async Task VerifyPendingLifecycleAsync(SwingPortfolioPaperFlowFixture fixture, PortfolioPick[] picks)
    {
        var afterClose = fixture.Clock.Now;
        var first = SwingPortfolioPaperFlowFixture.AsOf;
        var target = SwingPortfolioPaperFlowFixture.Target;
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var source = new SwingPortfolioContextService(db);
        var id = (await service.CreateAsync(owner, new("Waiting fixture", "india", 10000, null, "model"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
        await service.SetGrantAsync(owner, id, executor.PrincipalId, new(false, true), default);
        var old = new PortfolioPlan
        {
            Id = Guid.NewGuid(), PortfolioId = id, TargetSession = first, AsOfSession = first.AddDays(-1),
            At = afterClose.AddDays(-1), Active = true, ProfileVersion = 1, SnapshotId = "fixture", SourceDigest = "fixture"
        };
        db.Add(old);
        var candidates = (await source.BuildAsync("india", first, afterClose, default)).Candidates.ToDictionary(c => c.Ticker);
        var byTicker = new Dictionary<string, PortfolioWatchItem>();
        foreach (var ticker in new[] { "PAPERBUY", "PAPERSKIP", "NOSCAN", "EXPIRED", "STOPINTICK", "STILLWAIT" })
        {
            var item = new PortfolioWatchItem
            {
                Id = Guid.NewGuid(), PortfolioId = id, PlanId = old.Id, Rank = byTicker.Count + 1, Ticker = ticker,
                FirstSession = first, LastSession = ticker == "EXPIRED" ? first : target, Confidence = 80,
                Reason = "Original reason", SetupKey = candidates.TryGetValue(ticker, out var c)
                    ? PortfolioService.SetupKey(c) : "fixture-" + ticker, Status = "active",
                Trigger = 101m, MaxEntry = 102m, Stop = ticker == "PAPERSKIP" ? 100m : 95m, MaxQuantity = 4
            };
            db.Add(item);
            byTicker.Add(ticker, item);
            db.Add(new PortfolioPlanSelection(id, old.Id, ticker, item.Rank, 80, item.Reason, "origin-pivot",
                item.Stop, item.Trigger, item.MaxEntry, item.MaxQuantity));
            db.Add(new SwingEntryThesis(id, old.Id, ticker, item.Id, "Original setup", "Original confirmation",
                "Original invalidation", "Original priority", null, null));
        }
        await db.SaveChangesAsync();
        var before = Json(await service.PlanningScreenAsync(planner, id, source, default)).GetProperty("snapshotId").GetString();
        Assert.All(byTicker.Values, i => Assert.Equal("active", i.Status)); // reads never clean up
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReconcilePlanningWatchlistAsync(executor, id, default))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReconcilePlanningWatchlistAsync(planner, id, default, target))).Status);
        var cleaned = await service.ReconcilePlanningWatchlistAsync(planner, id, default, first);
        Assert.Equal((target, 1, 1), (cleaned.TargetSession, cleaned.Expired, cleaned.Invalidated));
        var again = await service.ReconcilePlanningWatchlistAsync(planner, id, default);
        Assert.Equal((cleaned.Revision, 0, 0), (again.Revision, again.Invalidated, again.Expired));
        Assert.Equal("invalidated", byTicker["PAPERSKIP"].Status);
        Assert.Equal("expired", byTicker["EXPIRED"].Status);
        Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == id
            && (a.Kind == "watchlist_invalidated" || a.Kind == "watchlist_expired")));
        var screen = Json(await service.PlanningScreenAsync(planner, id, source, default));
        var snapshot = screen.GetProperty("snapshotId").GetString();
        Assert.NotEqual(before, snapshot);
        Assert.Equal(0, screen.GetProperty("eligibleCount").GetInt32()); // same invalidated setup cannot return
        Assert.DoesNotContain("PAPERBUY", screen.GetRawText());
        Assert.DoesNotContain("NOSCAN", screen.GetRawText());
        var finalists = Json(await service.PlanningFinalistsAsync(planner, id, new(snapshot, []), source, default));
        Assert.DoesNotContain("PAPERBUY", finalists.GetRawText());
        Assert.DoesNotContain("NOSCAN", finalists.GetRawText());
        var legacy = Json(await service.PlanningContextAsync(planner, id, source, default));
        Assert.DoesNotContain("PAPERBUY", legacy.GetRawText());
        var selection = new PortfolioSelectionRequest(legacy.GetProperty("snapshotId").GetString(), id, target, []);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.SubmitPlanAsync(planner, id, selection with { Watchlist = [picks[0]] }, source, default))).Status);
        var empty = new PlanningFinalistSelectionRequest(snapshot, [], new(snapshot, id, target, []));
        var receipt = await service.SubmitFinalistsAsync(planner, id, empty, source, default);
        Assert.True(receipt.Created);
        Assert.Empty(receipt.Tickers); // immutable receipt describes the new selections, not the live queue
        Assert.False((await service.SubmitFinalistsAsync(planner, id, empty, source, default)).Created);
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == id));
        var state = Json(await service.AgentStateAsync(executor, id, default));
        var waiting = Assert.Single(state.GetProperty("watchlist").EnumerateArray(), i => i.GetProperty("ticker").GetString() == "NOSCAN");
        Assert.Equal(byTicker["NOSCAN"].Id, waiting.GetProperty("id").GetGuid());
        Assert.Equal(target.ToString("yyyy-MM-dd"), waiting.GetProperty("targetSession").GetString());
        Assert.Equal(first.ToString("yyyy-MM-dd"), waiting.GetProperty("firstSession").GetString());
        Assert.Equal("Original setup", waiting.GetProperty("entryThesis").GetProperty("setup").GetString());

        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        try
        {
            var tick = new PortfolioTickRequest(Guid.NewGuid(), receipt.Revision, "morning",
                [new("NOSCAN", 101, fixture.Clock.Now, "zerodha"), new("PAPERBUY", 103, fixture.Clock.Now, "zerodha"),
                 new("STOPINTICK", 95, fixture.Clock.Now, "zerodha"), new("STILLWAIT", 91, fixture.Clock.Now.AddMinutes(-5), "zerodha")], null);
            await service.ExecuteTickAsync(executor, id, tick, false, source, default);
            await service.ExecuteTickAsync(executor, id, tick, false, source, default);
            Assert.Equal("invalidated", byTicker["STOPINTICK"].Status);
            Assert.Equal("active", byTicker["STILLWAIT"].Status);
            Assert.Equal("active", byTicker["PAPERBUY"].Status); // gap above ceiling is not terminal
            Assert.Equal("converted", byTicker["NOSCAN"].Status);
            var fill = await db.Set<PortfolioPosition>().SingleAsync(p => p.PortfolioId == id);
            Assert.Equal((byTicker["NOSCAN"].Id, 4, 101m, 95m), (fill.WatchItemId!.Value, fill.Quantity, fill.Entry, fill.InitialStop));
            var thesis = await db.Set<SwingEntryThesis>().SingleAsync(t => t.FilledPositionId == fill.Id);
            Assert.Equal((old.Id, "Original setup"), (thesis.PlanId, thesis.Setup));
            Assert.Equal(1, await db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == id));
        }
        finally { fixture.Clock.Now = afterClose; }
    }
}
