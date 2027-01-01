using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed partial class NightlyWatchlistReviewSqlTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly DateOnly AsOf = SwingPortfolioPaperFlowFixture.AsOf;
    private static readonly DateOnly Target = SwingPortfolioPaperFlowFixture.Target;

    [PortfolioSqlFact]
    public async Task OnlyClaimedReviewJobsCanReadCompleteEvidenceAndReserveExactlyOnce()
    {
        var s = await Scenario.CreateAsync();
        await using var db = s.Fixture.Open();
        var service = s.Service(db);
        var source = new SwingPortfolioContextService(db);
        var screen = Json(await service.NightlyReviewScreenAsync(s.Run, s.Id, source, default));
        var snapshot = screen.GetProperty("snapshotId").GetString()!;
        Assert.Equal(8, screen.GetProperty("pendingCount").GetInt32());
        Assert.Equal(Target, screen.GetProperty("targetSession").Deserialize<DateOnly>());
        Assert.Contains(screen.GetProperty("candidates").EnumerateArray(),
            c => c.GetProperty("ticker").GetString() == s.NewTicker);
        Assert.DoesNotContain(screen.GetProperty("candidates").EnumerateArray(),
            c => c.GetProperty("ticker").GetString() == s.Items["keep"].Ticker);

        var request = new PlanningFinalistsRequest(snapshot, [s.NewTicker]);
        var submission = s.Request(snapshot);
        foreach (var actor in new[]
        {
            s.Owner, s.Planner with { WatchlistRunId = Guid.NewGuid() },
            s.Run with { WatchlistRunId = null },
            s.Run with { Worker = null },
            s.Run with { TenantId = Guid.NewGuid() }
        })
        {
            await ErrorAsync(404, () => service.NightlyReviewScreenAsync(actor, s.Id, source, default));
            await ErrorAsync(404, () => service.ReserveNightlyReviewAsync(actor, s.Id, new(snapshot, Target), source, default));
            await ErrorAsync(404, () => service.NightlyReviewContextAsync(actor, s.Id, request, source, default));
            await ErrorAsync(404, () => service.SubmitNightlyReviewAsync(actor, s.Id, submission, source, default));
        }
        await ErrorAsync(409, () => service.NightlyReviewScreenAsync(
            s.Run with { Worker = s.Run.Worker! with { LeaseId = Guid.NewGuid() } }, s.Id, source, default));
        await ErrorAsync(409, () => service.NightlyReviewContextAsync(s.Run, s.Id, request, source, default));
        await ErrorAsync(409, () => service.SubmitNightlyReviewAsync(s.Run, s.Id, submission, source, default));
        var before = await StateAsync(db, s.Id);
        await ErrorAsync(409, () => service.ReserveNightlyReviewAsync(s.Run, s.Id,
            new(snapshot, Target.AddDays(1)), source, default));
        Assert.Equal(before, await StateAsync(db, s.Id));

        var permit = await service.ReserveNightlyReviewAsync(s.Run, s.Id, new(snapshot, Target), source, default);
        Assert.Equal((s.Id, snapshot, Target, true, 150_000),
            (permit.PortfolioId, permit.SnapshotId, permit.TargetSession, permit.Reserved, permit.MaxMicroUsd));
        Assert.Equal(snapshot, Json(await service.NightlyReviewScreenAsync(s.Run, s.Id, source, default))
            .GetProperty("snapshotId").GetString());
        var reserved = await StateAsync(db, s.Id);
        await ErrorAsync(409, () => service.ReserveNightlyReviewAsync(s.Run, s.Id, new(snapshot, Target), source, default));
        Assert.Equal(reserved, await StateAsync(db, s.Id));

        var context = Json(await service.NightlyReviewContextAsync(s.Run, s.Id, request, source, default));
        Assert.Equal(snapshot, context.GetProperty("snapshotId").GetString());
        Assert.Equal(AsOf, context.GetProperty("asOfSession").Deserialize<DateOnly>());
        Assert.Equal(s.NewTicker, Assert.Single(context.GetProperty("candidates").EnumerateArray())
            .GetProperty("ticker").GetString());
        var pending = context.GetProperty("pending").EnumerateArray().ToDictionary(p => p.GetProperty("ticker").GetString()!);
        Assert.Equal(s.Items.Values.Where(i => i.Status == "active" && i.FirstSession <= Target && i.LastSession >= Target)
            .Select(i => i.Ticker).Order(), pending.Keys.Order());
        foreach (var role in new[] { "keep", "wait", "suspend", "retire" })
        {
            var item = pending[s.Items[role].Ticker];
            Assert.True(item.GetProperty("evidenceAvailable").GetBoolean());
            Assert.Equal(AsOf, item.GetProperty("completedBarSession").Deserialize<DateOnly>());
            Assert.Equal("Original setup " + role, item.GetProperty("entryThesis").GetProperty("setup").GetString());
            var candles = item.GetProperty("dailyCandles").EnumerateArray().ToArray();
            Assert.Equal(20, candles.Length);
            Assert.All(candles, c => Assert.Equal(6, c.GetArrayLength()));
            Assert.Equal(AsOf, candles[^1][0].Deserialize<DateOnly>());
            Assert.Equal(candles.Select(c => c[0].Deserialize<DateOnly>()).Order(),
                candles.Select(c => c[0].Deserialize<DateOnly>()));
            var expected = await db.IndianBars1D.AsNoTracking().Where(b => b.Ticker == s.Items[role].Ticker
                && b.BarDate <= AsOf).OrderByDescending(b => b.BarDate).Take(20).OrderBy(b => b.BarDate)
                .Select(b => new object?[] { b.BarDate, b.Open, b.High, b.Low, b.Close, b.Volume }).ToArrayAsync();
            Assert.Equal(Json(expected).GetRawText(), item.GetProperty("dailyCandles").GetRawText());
        }
        foreach (var role in new[] { "no-thesis", "short", "stale", "bad-bar" })
            Assert.False(pending[s.Items[role].Ticker].GetProperty("evidenceAvailable").GetBoolean());
        Assert.Equal(4, pending[s.Items["short"].Ticker].GetProperty("dailyCandles").GetArrayLength());
        Assert.NotEqual(AsOf, pending[s.Items["stale"].Ticker].GetProperty("completedBarSession").Deserialize<DateOnly>());
        Assert.Equal(JsonValueKind.Null, pending[s.Items["no-thesis"].Ticker].GetProperty("entryThesis").ValueKind);
        Assert.Equal(reserved, await StateAsync(db, s.Id));
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == s.Id));
    }

    [PortfolioSqlFact]
    public async Task CompleteReviewPreservesOriginalTermsRejectsStaleClaimsAndExecutesRerunPriority()
    {
        var s = await Scenario.CreateAsync();
        await using var db = s.Fixture.Open();
        var service = s.Service(db);
        var source = new SwingPortfolioContextService(db);
        var snapshot = await s.ReserveAsync(service, source);
        var original = await OriginalsAsync(db, s.Id);
        var before = await db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == s.Id);
        var request = s.Request(snapshot);
        var result = await service.SubmitNightlyReviewAsync(s.Run, s.Id, request, source, default);
        Assert.Equal(("reviewed", s.Id, Target, before.Revision + 1, 8),
            (result.Status, result.PortfolioId, result.TargetSession, result.Revision, result.ReviewedCount));
        Assert.Equal([s.NewTicker], result.Added);
        Assert.Equal([s.Items["keep"].Ticker], result.Retained);
        Assert.Equal([s.Items["wait"].Ticker], result.Waiting);
        Assert.Equal([s.Items["suspend"].Ticker], result.Suspended);
        Assert.Equal([s.Items["retire"].Ticker], result.Retired);
        Assert.Equal(s.Unavailable.Select(i => i.Ticker), result.Unavailable);
        Assert.Equal(request.Selection.Priority, result.Priority);
        Assert.NotEqual(s.OriginalPlanId, result.PlanId);
        Assert.Equal(original, await OriginalsAsync(db, s.Id));
        Assert.False(await db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.Id == s.OriginalPlanId).Select(p => p.Active).SingleAsync());
        var plan = await db.Set<PortfolioPlan>().AsNoTracking().SingleAsync(p => p.PortfolioId == s.Id && p.Active);
        Assert.Equal((result.PlanId, AsOf, Target), (plan.Id, plan.AsOfSession, plan.TargetSession));
        var items = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(i => i.PortfolioId == s.Id).ToDictionaryAsync(i => i.Ticker);
        foreach (var decision in request.Selection.Reviews)
        {
            var item = items[decision.Ticker];
            Assert.Equal(decision.Decision, item.ReviewState);
            Assert.Equal(decision.Reason, item.ReviewReason);
            Assert.Equal(Target, item.ReviewedForSession);
            Assert.Equal(s.Fixture.Clock.Now, item.ReviewedAt);
            Assert.Equal(decision.Decision == "retire" ? "omitted" : "active", item.Status);
            Assert.Equal(request.Selection.Priority.Contains(item.Ticker)
                ? (int?)(request.Selection.Priority.ToList().IndexOf(item.Ticker) + 1) : null, item.ReviewPriority);
        }
        var added = items[s.NewTicker];
        Assert.Equal((result.PlanId, 1), (added.PlanId, added.ReviewPriority));
        Assert.Equal(("keep", Target, s.Fixture.Clock.Now),
            (added.ReviewState, added.ReviewedForSession, added.ReviewedAt));
        Assert.Equal(request.Selection.Watchlist[0].EntryThesis!.PriorityRationale, added.ReviewReason);
        Assert.True(added.Rank > s.Items.Values.Where(i => i.Status == "active").Max(i => i.Rank));
        Assert.Equal(added.Rank, (await db.Set<PortfolioPlanSelection>().AsNoTracking()
            .SingleAsync(p => p.PortfolioId == s.Id && p.PlanId == result.PlanId)).Rank);
        var stored = await db.Set<WatchlistReviewRun>().AsNoTracking().SingleAsync(r => r.PortfolioId == s.Id);
        Assert.Equal((s.Run.WatchlistRunId!.Value, s.Run.PrincipalId, result.PlanId, snapshot),
            (stored.Id, stored.PrincipalId, stored.PlanId, stored.SnapshotId));
        Assert.Equal(Json(request.Selection.Reviews).GetRawText(), stored.DecisionsJson);
        Assert.Equal(Json(result).GetRawText(), stored.ResultJson);
        Assert.Equal(8, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == s.Id && a.Kind == "watchlist_review_decision"));
        Assert.Equal(1, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == s.Id && a.Kind == "watchlist_review_completed"));
        await AssertNoTradesAsync(db, s.Id);

        var published = await StateAsync(db, s.Id);
        await ErrorAsync(409, () => service.SubmitNightlyReviewAsync(s.Run, s.Id, request, source, default));
        Assert.Equal(published, await StateAsync(db, s.Id));
        var changed = request with { Selection = request.Selection with
        {
            Reviews = request.Selection.Reviews.Select((d, index) => index == 0 ? d with { Reason = "Changed replay reason" } : d).ToArray()
        } };
        await ErrorAsync(409, () => service.SubmitNightlyReviewAsync(s.Run, s.Id, changed, source, default));
        await ErrorAsync(409, () => service.ReserveNightlyReviewAsync(s.Run, s.Id, new(snapshot, Target), source, default));
        Assert.Equal(published, await StateAsync(db, s.Id));

        var nextRun = await s.ClaimReviewAsync(db, 1);
        var nextScreen = Json(await service.NightlyReviewScreenAsync(nextRun, s.Id, source, default));
        var nextSnapshot = nextScreen.GetProperty("snapshotId").GetString()!;
        Assert.NotEqual(snapshot, nextSnapshot);
        await service.ReserveNightlyReviewAsync(nextRun, s.Id, new(nextSnapshot, Target), source, default);
        var nextContext = Json(await service.NightlyReviewContextAsync(nextRun, s.Id, new(nextSnapshot, []), source, default));
        Assert.DoesNotContain(nextContext.GetProperty("pending").EnumerateArray(),
            p => p.GetProperty("ticker").GetString() == s.Items["retire"].Ticker);
        var nextDecisions = request.Selection.Reviews.Where(d => d.Decision != "retire")
            .Append(new(added.Id, added.Ticker, "keep", "New idea still satisfies its original entry terms.")).ToArray();
        var nextRequest = new SubmitWatchlistReview(nextSnapshot, [],
            new(nextSnapshot, s.Id, Target, [], nextDecisions, request.Selection.Priority));
        var reused = await service.SubmitNightlyReviewAsync(nextRun, s.Id, nextRequest, source, default);
        Assert.NotEqual(result.PlanId, reused.PlanId);
        Assert.Equal(3, await db.Set<PortfolioPlan>().CountAsync(p => p.PortfolioId == s.Id));
        Assert.Equal(2, await db.Set<WatchlistReviewRun>().CountAsync(r => r.PortfolioId == s.Id));
        Assert.Equal(original, await OriginalsAsync(db, s.Id));
        await AssertNoTradesAsync(db, s.Id);

        s.Fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        var observations = items.Values.Where(i => i.Status == "active")
            .Select(i => new PortfolioObservedPrice(i.Ticker, 101m, s.Fixture.Clock.Now, "zerodha")).ToArray();
        var tick = Json(await service.ExecuteTickAsync(s.Executor, s.Id,
            new(Guid.NewGuid(), reused.Revision, "morning", observations, null), false, source, default));
        var actions = tick.GetProperty("actions").EnumerateArray().ToArray();
        Assert.Equal(request.Selection.Priority,
            actions.Where(a => a.GetProperty("kind").GetString() == "entry").Select(a => a.GetProperty("ticker").GetString()));
        Assert.Contains(actions, a => a.GetProperty("ticker").GetString() == s.Items["suspend"].Ticker
            && a.GetProperty("reason").GetString() == "entry_suspended_by_review");
        foreach (var item in s.Unavailable)
            Assert.Contains(actions, a => a.GetProperty("ticker").GetString() == item.Ticker
                && a.GetProperty("reason").GetString() == "review_evidence_unavailable");
        Assert.Equal(request.Selection.Priority.Order(), (await db.Set<PortfolioPosition>().AsNoTracking()
            .Where(p => p.PortfolioId == s.Id).Select(p => p.Ticker).ToArrayAsync()).Order());
        Assert.Equal(3, await db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == s.Id));
        var detail = Json(await service.DetailAsync(s.Owner, s.Id, default));
        Assert.Equal("omitted", Assert.Single(detail.GetProperty("watchlist").EnumerateArray(),
            i => i.GetProperty("ticker").GetString() == s.Items["retire"].Ticker).GetProperty("status").GetString());
    }

    [PortfolioSqlFact]
    public async Task NewAboveBandPicksWaitWhileHeldAndSuspendedSetupsCannotOpenAnotherPosition()
    {
        var s = await Scenario.CreateAsync();
        await using var db = s.Fixture.Open();
        var service = s.Service(db);
        var source = new SwingPortfolioContextService(db);
        var snapshot = await s.ReserveAsync(service, source);
        var request = s.Request(snapshot);
        request = request with { Selection = request.Selection with
        {
            Watchlist = [request.Selection.Watchlist[0] with { Trigger = 98m, MaxEntry = 99m }]
        } };
        var review = await service.SubmitNightlyReviewAsync(s.Run, s.Id, request, source, default);
        var newItem = await db.Set<PortfolioWatchItem>().AsNoTracking()
            .SingleAsync(i => i.PortfolioId == s.Id && i.Ticker == s.NewTicker);
        Assert.Equal(("wait_for_retest", Target, s.Fixture.Clock.Now),
            (newItem.ReviewState, newItem.ReviewedForSession, newItem.ReviewedAt));
        Assert.Equal(request.Selection.Watchlist[0].EntryThesis!.PriorityRationale, newItem.ReviewReason);
        Assert.Equal(1, newItem.ReviewPriority);
        await AssertNoTradesAsync(db, s.Id);

        var held = new PortfolioPosition
        {
            Id = Guid.NewGuid(), PortfolioId = s.Id, Ticker = s.Items["keep"].Ticker,
            Quantity = 1, Entry = 100m, InitialStop = 95m, CurrentStop = 95m, EntryCost = 100.1m,
            OpenedAt = s.Fixture.Clock.Now.AddDays(-1), LastPrice = 100m, MarkAt = s.Fixture.Clock.Now,
            Source = "zerodha"
        };
        db.AddRange(held, new PortfolioCashEntry(Guid.NewGuid(), s.Id, Guid.NewGuid(), "entry",
            -held.EntryCost, s.Fixture.Clock.Now, "Existing holding before the next executable session."));
        await db.SaveChangesAsync();
        s.Fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        var tick = Json(await service.ExecuteTickAsync(s.Executor, s.Id,
            new(Guid.NewGuid(), review.Revision, "morning",
                [new(held.Ticker, 101m, s.Fixture.Clock.Now, "zerodha"),
                 new(s.NewTicker, 98.5m, s.Fixture.Clock.Now, "zerodha"),
                 new(s.Items["wait"].Ticker, 101m, s.Fixture.Clock.Now, "zerodha")], null),
            false, source, default));
        var actions = tick.GetProperty("actions").EnumerateArray().ToArray();
        Assert.Contains(actions, a => a.GetProperty("ticker").GetString() == held.Ticker
            && a.GetProperty("kind").GetString() == "watchlist"
            && a.GetProperty("reason").GetString() == "invalidated");
        Assert.Contains(actions, a => a.GetProperty("ticker").GetString() == s.Items["suspend"].Ticker
            && a.GetProperty("reason").GetString() == "entry_suspended_by_review");
        Assert.DoesNotContain(actions, a => a.GetProperty("kind").GetString() == "entry"
            && (a.GetProperty("ticker").GetString() == held.Ticker
                || a.GetProperty("ticker").GetString() == s.Items["suspend"].Ticker));
        Assert.Equal(held.Id, Assert.Single(await db.Set<PortfolioPosition>().AsNoTracking()
            .Where(p => p.PortfolioId == s.Id && p.Ticker == held.Ticker).ToArrayAsync()).Id);
        Assert.False(await db.Set<PortfolioPosition>().AnyAsync(p =>
            p.PortfolioId == s.Id && p.Ticker == s.Items["suspend"].Ticker));
        Assert.Equal([s.NewTicker, s.Items["wait"].Ticker],
            actions.Where(a => a.GetProperty("kind").GetString() == "entry").Select(a => a.GetProperty("ticker").GetString()));
    }

    [PortfolioSqlFact]
    public async Task InvalidDecisionsOrGlobalPriorityLeaveTheEntireReviewUnchanged()
    {
        var s = await Scenario.CreateAsync();
        await using var db = s.Fixture.Open();
        var service = s.Service(db);
        var source = new SwingPortfolioContextService(db);
        var snapshot = await s.ReserveAsync(service, source);
        var valid = s.Request(snapshot);
        var selection = valid.Selection;
        WatchlistReviewDecision[] Decision(string role, string decision) => selection.Reviews.Select(d =>
            d.WatchItemId == s.Items[role].Id ? d with { Decision = decision } : d).ToArray();
        WatchlistReviewSelection[] invalid =
        [
            selection with { Reviews = selection.Reviews.Skip(1).ToArray() },
            selection with { Reviews = selection.Reviews.Skip(1).Append(selection.Reviews[1]).ToArray() },
            selection with { Reviews = selection.Reviews.Select((d, i) => i == 0 ? d with { WatchItemId = Guid.NewGuid() } : d).ToArray() },
            selection with { Reviews = selection.Reviews.Select((d, i) => i == 0 ? d with { Ticker = s.NewTicker } : d).ToArray() },
            selection with { Reviews = Decision("keep", "buy") },
            selection with { Reviews = selection.Reviews.Select((d, i) => i == 0 ? d with { Reason = " " } : d).ToArray() },
            selection with { Reviews = Decision("wait", "keep") },
            selection with { Reviews = Decision("keep", "wait_for_retest") },
            selection with { Reviews = Decision("short", "keep") },
            selection with { Reviews = Decision("no-thesis", "retire") },
            selection with { Reviews = Decision("stale", "suspend") },
            selection with { Reviews = Decision("bad-bar", "wait_for_retest") },
            selection with { Priority = selection.Priority.Skip(1).ToArray() },
            selection with { Priority = [s.NewTicker, s.NewTicker, s.Items["keep"].Ticker] },
            selection with { Priority = [s.NewTicker, s.Items["wait"].Ticker, s.Items["suspend"].Ticker] },
            selection with { Priority = selection.Priority.Append(s.Items["retire"].Ticker).ToArray() },
            selection with { SnapshotId = "wrong" },
            selection with { PortfolioId = Guid.NewGuid() },
            selection with { TargetSession = Target.AddDays(1) },
            selection with { Watchlist = [selection.Watchlist[0], selection.Watchlist[0]] }
        ];
        var before = await StateAsync(db, s.Id);
        foreach (var malformed in invalid)
        {
            await ErrorAsync(400, () => service.SubmitNightlyReviewAsync(s.Run, s.Id,
                valid with { Selection = malformed }, source, default));
            Assert.Equal(before, await StateAsync(db, s.Id));
        }
        var result = await service.SubmitNightlyReviewAsync(s.Run, s.Id, valid, source, default);
        Assert.Equal(8, result.ReviewedCount);
        foreach (var missing in s.Unavailable)
        {
            var item = await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(i => i.Id == missing.Id);
            Assert.Equal(("active", "review_unavailable", (int?)null), (item.Status, item.ReviewState, item.ReviewPriority));
        }
        await AssertNoTradesAsync(db, s.Id);
    }

    [PortfolioSqlFact]
    public async Task SourceOrPortfolioChangesInvalidateReservedSnapshotsWithoutPaidRetries()
    {
        foreach (var changeSource in new[] { true, false })
        {
            var s = await Scenario.CreateAsync();
            await using var db = s.Fixture.Open();
            var service = s.Service(db);
            var source = new SwingPortfolioContextService(db);
            var snapshot = await s.ReserveAsync(service, source);
            if (changeSource)
            {
                var bar = await db.IndianBars1D.SingleAsync(b => b.Ticker == s.NewTicker && b.BarDate == AsOf);
                bar.Volume++;
                await db.SaveChangesAsync();
            }
            else
                await service.AdjustAsync(s.Owner, s.Id, new(1m, Guid.NewGuid(), "Revision fence fixture."), default);
            var current = Json(await service.NightlyReviewScreenAsync(s.Run, s.Id, source, default))
                .GetProperty("snapshotId").GetString()!;
            Assert.NotEqual(snapshot, current);
            var before = await StateAsync(db, s.Id);
            await ErrorAsync(409, () => service.NightlyReviewContextAsync(s.Run, s.Id, new(snapshot, [s.NewTicker]), source, default));
            await ErrorAsync(409, () => service.SubmitNightlyReviewAsync(s.Run, s.Id, s.Request(snapshot), source, default));
            await ErrorAsync(409, () => service.ReserveNightlyReviewAsync(s.Run, s.Id, new(snapshot, Target), source, default));
            await ErrorAsync(409, () => service.ReserveNightlyReviewAsync(s.Run, s.Id, new(current, Target), source, default));
            await ErrorAsync(409, () => service.NightlyReviewContextAsync(s.Run, s.Id, new(current, [s.NewTicker]), source, default));
            Assert.Equal(before, await StateAsync(db, s.Id));
            Assert.Equal(1, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == s.Id && a.Kind == "watchlist_review_started"));
            Assert.False(await db.Set<WatchlistReviewRun>().AnyAsync(r => r.PortfolioId == s.Id));
            await AssertNoTradesAsync(db, s.Id);
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, WebJson);

    private static async Task ErrorAsync(int status, Func<Task> action) =>
        Assert.Equal(status, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);

    private static async Task AssertNoTradesAsync(MarketEdgeDbContext db, Guid id)
    {
        Assert.False(await db.Set<PortfolioPosition>().AnyAsync(p => p.PortfolioId == id));
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(f => f.PortfolioId == id));
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == id));
        Assert.Single(await db.Set<PortfolioCashEntry>().Where(e => e.PortfolioId == id && e.Kind == "opening").ToArrayAsync());
        Assert.False(await db.Set<PortfolioCashEntry>().AnyAsync(e => e.PortfolioId == id && e.Kind != "opening" && e.Kind != "deposit"));
    }

    private static async Task<string> OriginalsAsync(MarketEdgeDbContext db, Guid id) => Json(new
    {
        Items = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(i => i.PortfolioId == id && i.Reason.StartsWith("Original reason "))
            .OrderBy(i => i.Ticker).Select(i => new
            {
                i.Id, i.PortfolioId, i.PlanId, i.Ticker, i.Rank, i.Confidence, i.Reason, i.SetupKey,
                i.Trigger, i.MaxEntry, i.Stop, i.MaxQuantity, i.FirstSession, i.LastSession
            }).ToArrayAsync(),
        Selections = await db.Set<PortfolioPlanSelection>().AsNoTracking()
            .Where(i => i.PortfolioId == id && i.Reason.StartsWith("Original reason ")).OrderBy(i => i.Ticker).ToArrayAsync(),
        Theses = await db.Set<SwingEntryThesis>().AsNoTracking()
            .Where(i => i.PortfolioId == id && i.Setup.StartsWith("Original setup ")).OrderBy(i => i.Ticker).ToArrayAsync()
    }).GetRawText();

    private static async Task<string> StateAsync(MarketEdgeDbContext db, Guid id) => Json(new
    {
        Portfolio = await db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == id),
        Plans = await db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.PortfolioId == id).OrderBy(p => p.Id).ToArrayAsync(),
        Items = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Id).ToArrayAsync(),
        Selections = await db.Set<PortfolioPlanSelection>().AsNoTracking().Where(i => i.PortfolioId == id)
            .OrderBy(i => i.PlanId).ThenBy(i => i.Ticker).ToArrayAsync(),
        Theses = await db.Set<SwingEntryThesis>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.WatchItemId).ToArrayAsync(),
        Runs = await db.Set<WatchlistReviewRun>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Id).ToArrayAsync(),
        Activity = await db.Set<PortfolioActivity>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Id).ToArrayAsync(),
        Cash = await db.Set<PortfolioCashEntry>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Id).ToArrayAsync(),
        Fills = await db.Set<PortfolioFill>().AsNoTracking().Where(i => i.PortfolioId == id).OrderBy(i => i.Id).ToArrayAsync()
    }).GetRawText();

    private sealed class Scenario
    {
        internal SwingPortfolioPaperFlowFixture Fixture { get; } = new(sharedMemoryOnly: true);
        internal PortfolioActor Owner { get; } = new(Guid.NewGuid(), Guid.NewGuid());
        internal PortfolioActor Planner { get; private set; }
        internal PortfolioActor Run { get; private set; }
        internal PortfolioActor Executor { get; private set; }
        internal Guid Id { get; private set; }
        internal Guid OriginalPlanId { get; } = Guid.NewGuid();
        internal string NewTicker { get; } = Ticker();
        internal Dictionary<string, PortfolioWatchItem> Items { get; } = [];
        internal IEnumerable<PortfolioWatchItem> Unavailable =>
            new[] { "no-thesis", "short", "stale", "bad-bar" }.Select(role => Items[role]);
        internal PortfolioService Service(MarketEdgeDbContext db) => new(db, Fixture.Clock);

        internal async Task<PortfolioActor> ClaimReviewAsync(MarketEdgeDbContext db, int? attempt = null)
        {
            var service = Service(db);
            await service.QueueReviewAsync(Owner, Id, new(1, null, Target, attempt), default);
            var claim = Assert.IsType<WorkerClaim>(await service.ClaimJobAsync(Owner, Id, true, default));
            return Owner with { Worker = claim, WatchlistRunId = claim.JobId };
        }

        internal async Task<string> ReserveAsync(PortfolioService service, SwingPortfolioContextService source)
        {
            var screen = Json(await service.NightlyReviewScreenAsync(Run, Id, source, default));
            var snapshot = screen.GetProperty("snapshotId").GetString()!;
            await service.ReserveNightlyReviewAsync(Run, Id, new(snapshot, Target), source, default);
            return snapshot;
        }

        internal SubmitWatchlistReview Request(string snapshot)
        {
            var decisions = new[]
            {
                new WatchlistReviewDecision(Items["keep"].Id, Items["keep"].Ticker, "keep", "Completed evidence supports the unchanged entry band."),
                new WatchlistReviewDecision(Items["wait"].Id, Items["wait"].Ticker, "wait_for_retest", "Above the ceiling; wait for a retest without chasing."),
                new WatchlistReviewDecision(Items["suspend"].Id, Items["suspend"].Ticker, "suspend", "Suspend entry while the setup consolidates."),
                new WatchlistReviewDecision(Items["retire"].Id, Items["retire"].Ticker, "retire", "Completed evidence no longer supports this setup.")
            }.Concat(Unavailable.Select(i => new WatchlistReviewDecision(i.Id, i.Ticker, "review_unavailable",
                "Required completed evidence or saved entry thesis is unavailable."))).ToArray();
            return new(snapshot, [NewTicker], new(snapshot, Id, Target,
                [new(NewTicker, 85m, "Fresh continuation is the strongest executable setup.", 100m, 102m, _stopEvidenceId, 4,
                    new("Stage two continuation above support.", "Enter only within the confirmed price band.",
                        "A break of the confirmed swing low invalidates entry.", "Prefer the fresh setup over carried opportunities."))],
                decisions, [NewTicker, Items["wait"].Ticker, Items["keep"].Ticker]));
        }

        internal static async Task<Scenario> CreateAsync()
        {
            var s = new Scenario();
            await using var db = s.Fixture.Open();
            // Reuse a prior paper-flow seed when the targeted SQL suite shares its database.
            if (!await db.IndianBars1D.AnyAsync(b => b.BarDate == AsOf && b.Close == 100m && b.Low == 98m
                && db.IndianBars1D.Count(h => h.Ticker == b.Ticker && h.BarDate <= AsOf) >= 200))
                await s.Fixture.SeedAsync(Ticker(), Ticker());
            var templateTicker = await db.IndianBars1D.AsNoTracking()
                .Where(b => b.BarDate == AsOf && b.Close == 100m && b.Low == 98m
                    && db.IndianBars1D.Count(h => h.Ticker == b.Ticker && h.BarDate <= AsOf) >= 200)
                .OrderBy(b => b.Ticker).Select(b => b.Ticker).FirstAsync();
            var bars = await db.IndianBars1D.AsNoTracking().Where(b => b.Ticker == templateTicker && b.BarDate <= AsOf)
                .OrderBy(b => b.BarDate).ToArrayAsync();
            var calendar = await db.Set<PortfolioExchangeSession>().Where(d => d.Market == "india").Select(d => d.Date).ToArrayAsync();
            foreach (var day in bars.Select(b => b.BarDate).Where(d => d >= AsOf.AddDays(-120) && !calendar.Contains(d)))
                db.Add(new PortfolioExchangeSession("india", day, Utc(day, 3, 45), Utc(day, 10, 0),
                    "nightly review fixture", Utc(AsOf.AddDays(-1), 0, 0)));
            await db.SaveChangesAsync();

            s.Planner = s.Owner with { PrincipalId = Guid.NewGuid() };
            s.Executor = s.Owner with { PrincipalId = Guid.NewGuid() };
            s.Id = (await new PortfolioService(db, s.Fixture.Clock).CreateAsync(s.Owner,
                new("Nightly SQL " + Guid.NewGuid().ToString("N"), "india", 10_000m, "Fixture preferences.", "fixture"), default)).Id;
            var model = new PortfolioModel
            {
                Id = Guid.NewGuid(), TenantId = s.Owner.TenantId, Name = "Fixture", Enabled = true,
                Version = 1, InputRate = 1, OutputRate = 1, ContextTokens = 100000, OutputTokens = 1000
            };
            db.AddRange(model, new PortfolioGrant(s.Id, s.Executor.PrincipalId, false, true));
            await db.SaveChangesAsync();
            db.Add(new PortfolioAutomation { PortfolioId = s.Id, TenantId = s.Owner.TenantId, ModelId = model.Id, Version = 1 });
            string[] roles = ["keep", "wait", "suspend", "retire", "no-thesis", "short", "stale", "bad-bar", "expired", "future", "inactive"];
            var tickers = roles.ToDictionary(role => role, _ => Ticker());
            db.AddRange(tickers.Values.Append(s.NewTicker)
                .Select(ticker => new IndianTicker { Ticker = ticker, Exchange = "NSE", Active = true }));
            await db.SaveChangesAsync();
            db.Add(new PortfolioPlan
            {
                Id = s.OriginalPlanId, PortfolioId = s.Id, TargetSession = AsOf, AsOfSession = AsOf.AddDays(-1),
                SnapshotId = "original", SourceDigest = "original", ProfileVersion = 1,
                At = s.Fixture.Clock.Now.AddDays(-1), Active = true
            });
            foreach (var role in roles)
            {
                var item = new PortfolioWatchItem
                {
                    Id = Guid.NewGuid(), PortfolioId = s.Id, PlanId = s.OriginalPlanId, Ticker = tickers[role],
                    Rank = s.Items.Count + 1, Confidence = 80m, Reason = "Original reason " + role,
                    SetupKey = "original-" + role, FirstSession = role == "future" ? Target.AddDays(1) : AsOf,
                    LastSession = role == "expired" ? AsOf : Target.AddDays(10), Status = role == "inactive" ? "removed" : "active",
                    Trigger = 100m, MaxEntry = 102m, Stop = 95m, MaxQuantity = 4
                };
                s.Items.Add(role, item);
                db.Add(item);
                db.Add(new PortfolioPlanSelection(s.Id, s.OriginalPlanId, item.Ticker, item.Rank, item.Confidence,
                    item.Reason, "original-stop", item.Stop, item.Trigger, item.MaxEntry, item.MaxQuantity));
                if (role != "no-thesis")
                    db.Add(new SwingEntryThesis(s.Id, s.OriginalPlanId, item.Ticker, item.Id, "Original setup " + role,
                        "Original confirmation " + role, "Original invalidation " + role, "Original priority " + role, null, null));
                var history = bars.TakeLast(role == "short" ? 4 : 25).Where(b => role != "stale" || b.BarDate != AsOf);
                foreach (var b in history)
                    db.Add(new IndianBar1D
                    {
                        Ticker = item.Ticker, BarDate = b.BarDate, Open = b.Open, High = role == "wait" && b.BarDate == AsOf ? 104m : b.High,
                        Low = b.Low, Close = role == "wait" && b.BarDate == AsOf ? 103m : b.Close,
                        Volume = role == "bad-bar" && b.BarDate == AsOf ? -1 : b.Volume
                    });
                db.Add(new IndianBar1D { Ticker = item.Ticker, BarDate = Target, Open = 999m, High = 1000m, Low = 998m, Close = 999m, Volume = 1 });
            }
            db.AddRange(bars.Select(b => new IndianBar1D
            {
                Ticker = s.NewTicker, BarDate = b.BarDate, Open = b.Open, High = b.High, Low = b.Low, Close = b.Close, Volume = b.Volume
            }));
            var stage = await db.IndianStageAnalysisResults.AsNoTracking().Where(r => r.IsStage2).OrderByDescending(r => r.RunId).FirstAsync();
            db.Add(new IndianStageAnalysisResult
            {
                RunId = stage.RunId, WeekNumber = stage.WeekNumber, Symbol = s.NewTicker, CompanyName = s.NewTicker,
                SectorId = stage.SectorId, SectorName = stage.SectorName, IsStage2 = true, Classification = "continuing",
                Quadrant = "leading", CreatedAt = stage.CreatedAt
            });
            var scanner = await db.IndianTechnicalScannerResults.AsNoTracking()
                .Where(r => r.ScanDate == AsOf.ToDateTime(TimeOnly.MinValue)).OrderByDescending(r => r.RunId).FirstAsync();
            db.Add(new IndianTechnicalScannerResult
            {
                RunId = scanner.RunId, ScannerName = scanner.ScannerName, ScanDate = scanner.ScanDate,
                Symbol = s.NewTicker, CreatedAt = scanner.CreatedAt
            });
            await db.SaveChangesAsync();
            var evidence = await new SwingPortfolioContextService(db).BuildAsync("india", AsOf, s.Fixture.Clock.Now, default);
            var candidate = Assert.Single(evidence.Candidates, c => c.Ticker == s.NewTicker);
            var stop = Assert.Single(candidate.ConfirmedSwingLows);
            s._stopEvidenceId = stop.Key;
            Assert.Equal(95m, stop.Value);
            s.Run = await s.ClaimReviewAsync(db);
            return s;
        }

        private string _stopEvidenceId = "";
        private static string Ticker() => "NR" + Guid.NewGuid().ToString("N")[..18].ToUpperInvariant();
        private static DateTimeOffset Utc(DateOnly day, int hour, int minute) =>
            new(day.ToDateTime(new(hour, minute), DateTimeKind.Utc));
    }
}
