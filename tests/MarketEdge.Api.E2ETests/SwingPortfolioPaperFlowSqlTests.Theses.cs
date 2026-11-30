using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed partial class SwingPortfolioPaperFlowSqlTests
{
    [PortfolioSqlFact]
    public async Task RotationReviewStartsAtFifthVerifiedMarketCloseNotAtFifthOpen()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var start = DateTimeOffset.Parse("2040-01-09T14:30:00Z");
        var opened = start.AddMinutes(10);
        foreach (var market in new[] { "us", "india" })
        {
            var marketOpen = market == "us" ? start : start.AddHours(-10);
            foreach (var days in new[] { 0, 1, 2, 3, 4, 7 })
            {
                var open = marketOpen.AddDays(days);
                db.Add(new PortfolioExchangeSession(market, DateOnly.FromDateTime(open.DateTime), open, open.AddHours(6),
                    "synthetic calendar", days == 3 ? start.AddYears(1) : start.AddDays(-1)));
            }
        }
        await db.SaveChangesAsync();
        var p = new PaperPortfolio { Name = "Synthetic", Market = "us", Currency = "USD" };
        var fifthClose = start.AddDays(7).AddHours(6);
        Assert.Equal(4, await service.CompletedSwingSessionsAsync(p, opened, fifthClose.AddTicks(-1), default));
        Assert.Equal(5, await service.CompletedSwingSessionsAsync(p, opened, fifthClose, default));
        p.Market = "india"; // The first India session had already closed at this opening instant.
        Assert.Equal(4, await service.CompletedSwingSessionsAsync(p, opened, fifthClose, default));
    }

    // Shares the paper-flow market evidence, but uses independent portfolios and a separate planner grant.
    private static async Task VerifyThesisPlanningAsync(SwingPortfolioPaperFlowFixture fixture, PortfolioPick[] picks)
    {
        await using var db = fixture.Open();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var service = new PortfolioService(db, fixture.Clock);
        var evidence = new SwingPortfolioContextService(db);
        var id = (await service.CreateAsync(owner, new("Thesis test", "india", 10000, null, "fixture"), default)).Id;
        var foreign = (await service.CreateAsync(owner, new("Other scope", "india", 10000, null, "fixture"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
        await service.SetGrantAsync(owner, foreign, planner.PrincipalId, new(true, false), default);
        var opened = DateTimeOffset.Parse("2023-12-29T04:30:00Z");
        var mark = DateTimeOffset.Parse("2024-01-04T09:30:00Z");
        foreach (var days in new[] { 0, 3, 4, 5 }) // Friday, Monday, Tuesday, Wednesday; fixture already has Thursday.
        {
            var open = opened.AddDays(days).AddMinutes(-45);
            db.Add(new PortfolioExchangeSession("india", DateOnly.FromDateTime(open.DateTime), open, open.AddHours(6.25),
                "synthetic fixture", opened.AddDays(-1)));
        }
        var weekend = opened.AddDays(1);
        db.Add(new PortfolioExchangeSession("india", DateOnly.FromDateTime(weekend.DateTime), weekend, weekend.AddHours(6),
            "not verified yet", fixture.Clock.Now.AddDays(1)));
        PortfolioPosition Holding(string ticker, Guid portfolio, DateTimeOffset since, decimal stop) =>
            new() { Id = Guid.NewGuid(), PortfolioId = portfolio, Ticker = ticker, Quantity = 1, Entry = 100,
                InitialStop = 90, CurrentStop = stop, EntryCost = 100.1m, OpenedAt = since,
                MarkAt = mark, LastPrice = 104, Source = "zerodha" };
        var eligible = Holding("STALLED", id, opened, 90);
        var young = Holding("YOUNG", id, opened.AddDays(3), 90);
        var protectedHolding = Holding("PROTECTED", id, opened, 100);
        var other = Holding("FOREIGN", foreign, opened, 90);
        db.AddRange(eligible, young, protectedHolding, other);
        await db.SaveChangesAsync();

        async Task<PortfolioPlanResult> Submit(IReadOnlyList<PortfolioPick> chosen, Action<JsonElement>? inspect = null)
        {
            var context = Json(await service.PlanningContextAsync(planner, id, evidence, default));
            Assert.False(context.TryGetProperty("acceptedPlan", out _));
            inspect?.Invoke(context);
            return await service.SubmitPlanAsync(planner, id,
                new(context.GetProperty("snapshotId").GetString(), id, SwingPortfolioPaperFlowFixture.Target, chosen),
                evidence, default);
        }
        PortfolioPick Nominate(Guid target) => picks[0] with
        {
            Replacement = new(target, "The new setup is near its confirmed low while the old holding has failed to advance.")
        };
        async Task Reject(params PortfolioPick[] chosen) =>
            Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(chosen))).Status);

        await Reject(picks[0], picks[1] with { EntryThesis = null });
        await Reject(picks[0] with { EntryThesis = picks[0].EntryThesis! with { Invalidation = "   " } });
        await Reject(picks[0] with { EntryThesis = picks[0].EntryThesis! with { Setup = new string('x', 401) } });
        await Reject(picks[0] with { EntryThesis = picks[0].EntryThesis! with { Setup = picks[0].Reason! } });
        await Reject(picks[1], Nominate(eligible.Id));
        await Reject(Nominate(young.Id));
        await Reject(Nominate(protectedHolding.Id));
        await Reject(Nominate(other.Id));
        await Reject(picks[0] with { Replacement = new(eligible.Id, " ") });
        await Reject(picks[0] with { Replacement = new(eligible.Id, new string('a', 601)) });
        Assert.False(await db.Set<PortfolioPlan>().AnyAsync(p => p.PortfolioId == id));

        var nomination = Nominate(eligible.Id);
        var first = await Submit([nomination], context =>
        {
            Assert.Equal(3, context.GetProperty("maxOpenSwingPositions").GetInt32());
            var holdings = context.GetProperty("positions").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());
            Assert.Equal(3, holdings.Count);
            var oldest = holdings[eligible.Id];
            Assert.Equal(5, oldest.GetProperty("completedSessions").GetInt32());
            Assert.Equal(opened, oldest.GetProperty("openedAt").GetDateTimeOffset());
            Assert.Equal(104m, oldest.GetProperty("lastPrice").GetDecimal());
            Assert.Equal(mark, oldest.GetProperty("markAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, oldest.GetProperty("entryThesis").ValueKind);
            Assert.True(oldest.GetProperty("rotationReviewEligible").GetBoolean());
            Assert.False(holdings[young.Id].GetProperty("rotationReviewEligible").GetBoolean());
            Assert.False(holdings[protectedHolding.Id].GetProperty("rotationReviewEligible").GetBoolean());
        });
        var detail = Json(await service.DetailAsync(owner, id, default));
        var watch = Assert.Single(detail.GetProperty("watchlist").EnumerateArray());
        Assert.Equal(nomination.Replacement, watch.GetProperty("replacement").Deserialize<PortfolioReplacement>(WebJson));
        Assert.Equal(nomination.EntryThesis, watch.GetProperty("entryThesis").Deserialize<PortfolioEntryThesis>(WebJson));
        Assert.Empty(detail.GetProperty("positionTheses").EnumerateObject());
        var item = await db.Set<PortfolioWatchItem>().SingleAsync(i => i.PortfolioId == id && i.PlanId == first.PlanId);
        var filled = Holding(item.Ticker, id, fixture.Clock.Now, 95);
        filled.WatchItemId = item.Id;
        db.Add(filled);
        var bound = await db.Set<SwingEntryThesis>().SingleAsync(t => t.PlanId == first.PlanId);
        bound.BindFill(filled, item);
        item.Status = "converted";
        await db.SaveChangesAsync();

        // A later plan may omit a current holding, but closing it does not make the same setup new.
        await service.SettingsAsync(owner, id, new("Thesis test", "Second plan", "fixture", first.Revision), default);
        var second = await Submit([picks[1]], context =>
        {
            var held = Assert.Single(context.GetProperty("positions").EnumerateArray(), p => p.GetProperty("id").GetGuid() == filled.Id);
            Assert.Equal(nomination.EntryThesis, held.GetProperty("entryThesis").Deserialize<PortfolioEntryThesis>(WebJson));
        });
        filled.Status = "closed";
        filled.ClosedAt = fixture.Clock.Now;
        await db.SaveChangesAsync();
        await service.SettingsAsync(owner, id, new("Thesis test", "Third plan", "fixture", second.Revision), default);
        var revised = picks[0] with { EntryThesis = nomination.EntryThesis! with { Setup = "The later pullback reclaimed its pivot." } };
        var repeat = await Assert.ThrowsAsync<PortfolioError>(() => Submit([revised]));
        Assert.Equal(409, repeat.Status);
        await Submit([]);
        detail = Json(await service.DetailAsync(owner, id, default));
        var updated = Assert.Single(detail.GetProperty("watchlist").EnumerateArray());
        Assert.Equal(picks[1].Ticker, updated.GetProperty("ticker").GetString());
        Assert.Equal(picks[1].EntryThesis, updated.GetProperty("entryThesis").Deserialize<PortfolioEntryThesis>(WebJson));
        Assert.Equal(first.PlanId, item.PlanId);
        var history = detail.GetProperty("positionTheses").GetProperty(filled.Id.ToString());
        Assert.Equal(nomination.EntryThesis, history.GetProperty("entryThesis").Deserialize<PortfolioEntryThesis>(WebJson));
        Assert.Equal(nomination.Replacement, history.GetProperty("replacement").Deserialize<PortfolioReplacement>(WebJson));

        // A pre-upgrade publication is still a receipt. A read/replay must not invent or backfill a thesis.
        var legacy = new PortfolioPlan
        {
            Id = Guid.NewGuid(), PortfolioId = foreign, At = fixture.Clock.Now, Active = true,
            AsOfSession = SwingPortfolioPaperFlowFixture.AsOf, TargetSession = SwingPortfolioPaperFlowFixture.Target,
            ProfileVersion = 1, SnapshotId = "legacy-context", SourceDigest = "legacy-evidence"
        };
        var legacyItem = new PortfolioWatchItem
        {
            Id = Guid.NewGuid(), PortfolioId = foreign, PlanId = legacy.Id, Ticker = picks[0].Ticker!,
            FirstSession = legacy.TargetSession, LastSession = legacy.TargetSession, Rank = 1, Reason = "Old reason",
            Trigger = 100, Stop = 95, MaxEntry = 102, MaxQuantity = 1, SetupKey = "legacy-setup"
        };
        db.AddRange(legacy, legacyItem, new PortfolioPlanSelection(foreign, legacy.Id, legacyItem.Ticker, 1, 80,
            legacyItem.Reason, picks[0].StopEvidenceId!, 95, 100, 102, 1));
        await db.SaveChangesAsync();
        var legacyContext = Json(await service.PlanningContextAsync(planner, foreign, evidence, default));
        Assert.False(legacyContext.TryGetProperty("candidates", out _));
        Assert.Equal(legacy.Id, legacyContext.GetProperty("acceptedPlan").GetProperty("planId").GetGuid());
        var replay = await service.SubmitPlanAsync(planner, foreign,
            new(legacyContext.GetProperty("snapshotId").GetString(), foreign, legacy.TargetSession, []), evidence, default);
        Assert.False(replay.Created);
        Assert.Equal(legacy.Id, replay.PlanId);
        Assert.Equal([legacyItem.Ticker], replay.Tickers);
        Assert.False(await db.Set<SwingEntryThesis>().AnyAsync(t => t.PortfolioId == foreign));
        detail = Json(await service.DetailAsync(owner, foreign, default));
        var legacyWatch = Assert.Single(detail.GetProperty("watchlist").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, legacyWatch.GetProperty("entryThesis").ValueKind);
        Assert.Equal(JsonValueKind.Null, legacyWatch.GetProperty("replacement").ValueKind);
    }
}
