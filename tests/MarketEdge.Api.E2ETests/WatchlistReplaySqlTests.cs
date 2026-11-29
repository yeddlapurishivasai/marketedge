using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketEdge.Api.E2ETests;

public sealed class WatchlistReplaySqlTests
{
    [PortfolioSqlFact]
    public async Task UsOwnerAndPlannerShareOneEmptyPublicationPerLogicalRun()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = DateTimeOffset.Parse("2024-01-04T20:00:00Z");
        var open = DateTimeOffset.Parse("2024-01-04T14:30:00Z");
        var target = DateOnly.FromDateTime(open.AddDays(1).UtcDateTime);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('stage2_analysis', 'us', '2023-W52', 'completed', '2023-12-30T14:30:00', '2023-12-30T15:00:00');
            INSERT dbo.USStageAnalysisResults (RunId, WeekNumber, Symbol, CompanyName, SectorId, SectorName, IsStage2)
            VALUES (SCOPE_IDENTITY(), '2023-W52', 'WATCHTEST', 'Fixture', 1, 'Fixture', 0);
            """);
        foreach (var day in Enumerable.Range(0, 20).Select(i => open.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
            db.Add(new PortfolioExchangeSession("us", DateOnly.FromDateTime(day.UtcDateTime), day,
                day.AddHours(6.5), "synthetic fixture", open.AddDays(-1)));
        await db.SaveChangesAsync();
        var service = new PortfolioService(db, fixture.Clock);
        var evidence = new SwingPortfolioContextService(db);
        var id = (await service.CreateAsync(owner, new("US replay", "us", 100, null, "fixture"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);

        async Task<PortfolioPlanResult> Submit(PortfolioSelectionRequest selection, DateOnly? intended = null)
        {
            await using var scoped = fixture.Open();
            return await new PortfolioService(scoped, fixture.Clock).SubmitPlanAsync(planner, id, selection,
                new SwingPortfolioContextService(scoped), default, intended);
        }
        async Task<PortfolioPlanResult> OwnerRun(IAzureAiFoundryClient model)
        {
            await using var scoped = fixture.Open();
            return await new PortfolioService(scoped, fixture.Clock).RunWatchlistAsync(owner, id,
                new SwingPortfolioContextService(scoped), model, NullLogger<PortfolioService>.Instance, default);
        }
        async Task<PortfolioSelectionRequest> Selection(DateOnly? intended = null)
        {
            var context = JsonSerializer.SerializeToElement(await service.PlanningContextAsync(planner, id, evidence, default, intended), Web);
            return new(context.GetProperty("snapshotId").GetString(), id, target, []);
        }

        var initial = await Selection();
        var session = target.AddDays(-1);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Selection(session))).Status);
        // Force two owner selections to overlap. Race both with authenticated submissions
        // on separate connections; only the winner may bump the revision or emit completion.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var model = new Model(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 2) selecting.SetResult();
            await gate.Task.WaitAsync(ct);
            return initial;
        });
        var a = OwnerRun(model);
        var b = OwnerRun(model);
        await selecting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var c = Submit(initial);
        var d = Submit(initial);
        gate.SetResult();
        var receipts = await Task.WhenAll(a, b, c, d);
        Assert.Single(receipts, r => r.Created);
        var planId = Assert.Single(receipts.Select(r => r.PlanId).Distinct());
        var revision = Assert.Single(receipts.Select(r => r.Revision).Distinct());
        Assert.All(receipts, r => { Assert.Empty(r.Tickers); Assert.Equal(0, r.Count); Assert.Equal(target, r.TargetSession); });
        var never = new Model((_, _) => throw new InvalidOperationException("Should not reselect."));
        Assert.Equal(planId, (await OwnerRun(never)).PlanId);
        Assert.Equal(1, await db.Set<PortfolioPlan>().CountAsync(x => x.PortfolioId == id));
        Assert.Equal(1, await db.Set<PortfolioActivity>().CountAsync(x => x.PortfolioId == id && x.Kind == "plan_published"));

        fixture.Clock.Now = open.AddHours(7);
        Assert.False((await OwnerRun(never)).Created); // unchanged post-close evidence
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET RSScore=42 WHERE Symbol='WATCHTEST'");
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(initial))).Status);
        var scheduled = await Selection(session);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(scheduled))).Status); // no downgrade
        fixture.Clock.Now = open.AddHours(15); // following NY date, before next session opens
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(scheduled, session))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Selection(session))).Status);
        fixture.Clock.Now = open.AddHours(7);
        var final = await Submit(scheduled, session);
        Assert.True(final.Created);
        Assert.NotEqual(planId, final.PlanId);
        Assert.Equal(revision + 1, final.Revision);
        Assert.False((await Submit(scheduled, session)).Created);
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET RSScore=43 WHERE Symbol='WATCHTEST'");
        Assert.Equal(final.PlanId, (await OwnerRun(never)).PlanId); // later final drift cannot republish

        db.ChangeTracker.Clear();
        var old = await Selection();
        await service.SettingsAsync(owner, id, new("US replay", "Changed planning preference", "fixture", final.Revision), default);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(old))).Status);
        var changed = await Submit(await Selection());
        Assert.True(changed.Created);
        Assert.NotEqual(final.PlanId, changed.PlanId);
        Assert.False((await OwnerRun(never)).Created);

        // Never answer a replay from a cached result when current evidence is blocked.
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET WeekNumber='2023-W51' WHERE Symbol='WATCHTEST'");
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => OwnerRun(never))).Status);
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET WeekNumber='2023-W52' WHERE Symbol='WATCHTEST'");
        var fresh = await Selection();
        fixture.Clock.Now = open.AddDays(1).AddMinutes(1);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(fresh))).Status);
        fixture.Clock.Now = open.AddHours(7);
        db.ChangeTracker.Clear();
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(false, false), default);
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(fresh))).Status);
        Assert.Equal(3, await db.Set<PortfolioPlan>().CountAsync(x => x.PortfolioId == id));
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed class Model(Func<string, CancellationToken, Task<PortfolioSelectionRequest>> reply) : IAzureAiFoundryClient
    {
        public async Task<FoundryResponse> CreateResponseAsync(string instructions, string input, bool enableWebSearch,
            int maxOutputTokens, CancellationToken cancellationToken = default) =>
            new(JsonSerializer.Serialize(await reply(input, cancellationToken), Web), new AiInferenceUsage(0, 0, 0));
    }
}
