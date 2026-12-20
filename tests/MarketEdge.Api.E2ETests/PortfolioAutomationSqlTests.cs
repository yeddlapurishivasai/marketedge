using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class PortfolioAutomationSqlTests
{
    private readonly Lazy<SwingPortfolioPaperFlowFixture> database = new(() => new(sharedMemoryOnly: true));
    private SwingPortfolioPaperFlowFixture fixture => database.Value;
    private readonly PortfolioActor owner = new(Guid.NewGuid(), Guid.NewGuid());
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Portfolios:AllowYahooFills"] = "true" }).Build();
    private readonly Providers providers = new();
    private static readonly DateOnly Target = SwingPortfolioPaperFlowFixture.Target;

    private PortfolioService Service(MarketEdgeDbContext db) => new(db, fixture.Clock, config);
    private PortfolioJobs Jobs(MarketEdgeDbContext db, Providers? feed = null) => new(db, fixture.Clock, Service(db),
        new(db), new(new BrokerSessions(db, keys, fixture.Clock), feed ?? providers, null!), providers, providers,
        keys, NullLogger<PortfolioJobs>.Instance);

    private async Task<Guid> SetupAsync(MarketEdgeDbContext db, bool telegram)
    {
        if (!await db.Set<PortfolioExchangeSession>().AnyAsync(s => s.Date == Target && s.Market == "india"))
            await fixture.SeedAsync();
        var model = new PortfolioModel
        {
            TenantId = owner.TenantId, Id = Guid.NewGuid(), Name = "Swing", Version = 1,
            Deployment = "gpt-5-mini", Endpoint = "https://fixture.openai.azure.com/openai/v1/responses",
            InputRate = 0.25m, OutputRate = 1, ContextTokens = 64000, OutputTokens = 4096, Enabled = true
        };
        model.ProtectedKey = PortfolioProtection.Model(keys, model).Protect("synthetic");
        db.Add(model);
        var bot = new PortfolioBot { TenantId = owner.TenantId, Version = 1 };
        bot.ProtectedToken = PortfolioProtection.Bot(keys, bot).Protect("test");
        db.Add(bot);
        await db.SaveChangesAsync();
        var destinations = telegram ? new[] { Guid.NewGuid(), Guid.NewGuid() } : [];
        foreach (var destination in destinations)
            db.Add(new PortfolioDestination
            {
                Id = destination, TenantId = owner.TenantId, Name = "Group", ChatId = destination == destinations[0] ? -10042 : -10043,
                ThreadId = 7, Enabled = true, BotVersion = 1, Version = 1
            });
        var sessions = new BrokerSessions(db, keys, fixture.Clock);
        var broker = await sessions.ConfigureAsync(owner, null, new("zerodha", "Selected", "test", "secret", false), default);
        var account = await sessions.GetAsync(owner, broker.Id, default);
        await sessions.ConnectAsync(account, new("Test", "token", fixture.Clock.Now.AddDays(5)), default);
        var service = Service(db);
        var book = await service.CreateAsync(owner, new("Test", "india", 10000m, "", "fixture"), default);
        var view = await service.AutomationAsync(owner, book.Id, default);
        Assert.True(view.Settings.AutoStart && view.Settings.NightlyEnabled);
        await service.SaveAutomationAsync(owner, book.Id, view.Settings with
        {
            ModelId = model.Id, AccountId = broker.Id, BudgetUsd = 0.34m, DestinationIds = destinations
        }, default);
        return book.Id;
    }

    [PortfolioSqlFact]
    public async Task OpeningRequiresTheFirstCompletedBenchmarkCandleAndIgnoresCalendarRows()
    {
        await using var db = fixture.Open();
        await using var tx = await db.Database.BeginTransactionAsync();
        var day = new DateOnly(2050, 1, 3);
        var service = Service(db);
        fixture.Clock.Now = DateTimeOffset.Parse("2050-01-03T03:49:59Z");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO portfolio.ExchangeSessions (Market,[Date],[Open],[Close],[Source],VerifiedAt)
            VALUES ('india','20500103','2050-01-03T03:45:00Z','2050-01-03T10:00:00Z','unused','2050-01-01');
            """);
        Assert.False(await service.ObserveOpeningAsync("india", day, providers, default));
        Assert.Empty(providers.IndexReads);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(1);
        Assert.False(await service.ObserveOpeningAsync("india", day, providers, default));
        Assert.Empty(await PortfolioService.TradingSessions(db, fixture.Clock.Now).Where(s => s.Date == day).ToListAsync());
        Assert.Equal(("india", "^NSEI", fixture.Clock.Now), Assert.Single(providers.IndexReads));
        providers.IndexPrice = 123.45m;
        Assert.True(await service.ObserveOpeningAsync("india", day, providers, default));
        Assert.True(await service.ObserveOpeningAsync("india", day, providers, default));
        Assert.Equal(2, providers.IndexReads.Count);
        var observed = await PortfolioService.TradingSessions(db, fixture.Clock.Now).SingleAsync(s => s.Date == day);
        Assert.Equal(providers.IndexPrice, observed.CandleClose);
        fixture.Clock.Now = DateTimeOffset.Parse("2050-01-03T14:35:00Z");
        Assert.True(await service.ObserveOpeningAsync("us", day, providers, default));
        Assert.Equal(("us", "^GSPC", fixture.Clock.Now), providers.IndexReads.Last());
        Assert.Equal(DateTimeOffset.Parse("2050-07-05T13:30:00Z"), PortfolioService.RegularHours("us", new(2050, 7, 5)).Open);
    }

    [PortfolioSqlFact]
    public async Task SaveAndRunCountsTenActualOpensNotFutureDates()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var original = await service.AutomationAsync(owner, id, default);
        async Task<string?> DisplayedExpiry() => JsonSerializer.SerializeToElement(await service.DetailAsync(owner, id, default))
            .GetProperty("Watchlist")[0].GetProperty("LastSession").GetString();
        var draft = original.Settings with { AccountId = null, AutoStart = false, BudgetUsd = 0.15m };
        var withoutModel = await service.SaveAutomationAsync(owner, id, draft with { ModelId = null }, default);
        draft = draft with { Version = withoutModel.Settings.Version };
        fixture.Clock.Now = original.NextReview!.Value;
        var dates = await db.Set<PortfolioExchangeSession>().AsNoTracking()
            .Where(s => s.Market == "india" && s.Date >= Target && s.Date <= Target.AddDays(40) && s.VerifiedAt <= fixture.Clock.Now)
            .OrderBy(s => s.Date).ToArrayAsync();
        var through = dates[7].Date;
        var status = await service.AutomationAsync(owner, id, default);
        Assert.False(status.CanReview);
        Assert.Equal(new ReviewWindow(Target, SwingPortfolioPaperFlowFixture.AsOf, null, null), status.ReviewWindow);
        Assert.Null(status.NextReview);
        Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
        var request = new ReviewCommand(draft.Version, draft);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.QueueReviewAsync(owner, id, request with { TargetSession = Target.AddDays(1) }, default))).Status);
        Assert.Null((await service.AutomationAsync(owner, id, default)).Settings.ModelId);
        Assert.False(await db.Set<PortfolioWorkerJob>().AnyAsync(j => j.PortfolioId == id));
        var receipt = await service.QueueReviewAsync(owner, id, request, default);
        Assert.Equal("queued", receipt.Status);
        var saved = await service.AutomationAsync(owner, id, default);
        Assert.Equal(draft.ModelId, saved.Settings.ModelId);
        Assert.True(saved.Settings.NightlyEnabled);
        Assert.Null(saved.NextReview);
        providers.SelectEntry = true;
        await using var worker = fixture.Open();
        await Jobs(worker).RunAsync(new(owner.TenantId, owner.PrincipalId, id), true, default);
        var job = await db.Set<PortfolioWorkerJob>().AsNoTracking().SingleAsync(j => j.Id == receipt.Id);
        Assert.True(job.Status == "completed", job.Detail);
        Assert.Equal(150000, job.BudgetMicroUsd);
        var pick = await db.Set<PortfolioWatchItem>().SingleAsync(i => i.PortfolioId == id);
        Assert.Equal(Target, pick.FirstSession);
        Assert.Null(pick.LastSession);
        Assert.Null(await DisplayedExpiry());
        var parts = await db.Set<PortfolioNotificationPart>().Where(p => p.PortfolioId == id).ToArrayAsync();
        Assert.Equal(2, parts.Length);
        Assert.All(parts, p => Assert.Contains("Next trading day for 10 trading sessions", p.Message));
        var book = await db.Set<PaperPortfolio>().SingleAsync(p => p.Id == id);
        var tenth = dates[9].Date;
        var after = tenth.AddDays(1);
        fixture.Clock.Now = dates[9].Open.AddMinutes(4);
        Assert.Null(await DisplayedExpiry());
        fixture.Clock.Now = dates[9].Open.AddMinutes(5);
        Assert.Equal(tenth.ToString("yyyy-MM-dd"), await DisplayedExpiry());
        Assert.True(await PortfolioService.UnexpiredItems(db, book, tenth, fixture.Clock.Now).AnyAsync());
        Assert.False(await PortfolioService.UnexpiredItems(db, book, after, fixture.Clock.Now).AnyAsync());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        db.Add(new PortfolioGrant(id, planner.PrincipalId, true, false));
        await db.SaveChangesAsync();
        await service.ReconcilePlanningWatchlistAsync(planner, id, default);
        var resolved = await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(i => i.PortfolioId == id);
        Assert.Equal(tenth, resolved.LastSession);
        Assert.Equal("active", resolved.Status);
        var fixedPick = await db.Set<PortfolioWatchItem>().SingleAsync(i => i.PortfolioId == id);
        fixedPick.LastSession = through;
        await db.SaveChangesAsync();
        Assert.Equal(through.ToString("yyyy-MM-dd"), await DisplayedExpiry());
        Assert.False(await PortfolioService.UnexpiredItems(db, book, tenth, fixture.Clock.Now).AnyAsync());
        Assert.Equal(2, providers.Calls);
    }

    [PortfolioSqlFact]
    public async Task ScheduledReviewWithoutFutureDatesRunsOnceAndCanBeReusedManually()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var original = await service.AutomationAsync(owner, id, default);
        fixture.Clock.Now = original.NextReview!.Value;
        var upcoming = db.Set<PortfolioExchangeSession>().Where(s => s.Market == "india"
            && s.Date >= Target && s.Date <= Target.AddDays(40));
        var dates = await upcoming.AsNoTracking().ToArrayAsync();
        try
        {
            await upcoming.ExecuteUpdateAsync(set => set.SetProperty(s => s.VerifiedAt, fixture.Clock.Now.AddDays(1)));
            var ready = await service.AutomationAsync(owner, id, default);
            Assert.True(ready.CanReview);
            Assert.Equal(fixture.Clock.Now, ready.NextReview);
            providers.SelectEntry = true;
            var jobs = Jobs(db);
            await jobs.RunAsync(new(owner.TenantId, owner.PrincipalId, id), true, default);
            var job = await db.Set<PortfolioWorkerJob>().AsNoTracking().SingleAsync(j => j.PortfolioId == id);
            Assert.True(job.Status == "completed", job.Detail);
            var detail = JsonSerializer.SerializeToElement(await service.DetailAsync(owner, id, default));
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("WatchlistPlan").GetProperty("TargetSession").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("Watchlist")[0].GetProperty("FirstSession").ValueKind);
            var parts = await db.Set<PortfolioNotificationPart>().Where(p => p.PortfolioId == id).ToArrayAsync();
            Assert.Equal(2, parts.Length);
            Assert.All(parts, p => Assert.Contains("Next trading day", p.Message));
            Assert.Equal("already_reviewed", (await service.QueueReviewAsync(owner, id, new(ready.Settings.Version), default)).Status);
            Assert.Null((await service.AutomationAsync(owner, id, default)).NextReview);
            Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
            Assert.Equal(2, providers.Calls);
        }
        finally
        {
            foreach (var session in dates)
                await upcoming.Where(s => s.Date == session.Date).ExecuteUpdateAsync(set => set.SetProperty(s => s.VerifiedAt, session.VerifiedAt));
        }
    }

    [PortfolioSqlFact]
    public async Task SaveAndRunChecksVersionsAndNeverQueuesAnInSessionOrInvalidDraft()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, false);
        var service = Service(db);
        var saved = (await service.AutomationAsync(owner, id, default)).Settings;
        var draft = saved with { AccountId = null, AutoStart = false, NightlyEnabled = false, BudgetUsd = 0.15m };
        var command = new ReviewCommand(saved.Version, draft, Target);
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id,
            command with { Settings = draft with { ModelId = Guid.NewGuid() } }, default));
        var afterClose = fixture.Clock.Now;
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        Assert.Null((await service.AutomationAsync(owner, id, default)).ReviewWindow);
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, command, default));
        Assert.False(await db.Set<PortfolioWorkerJob>().AnyAsync(j => j.PortfolioId == id));
        fixture.Clock.Now = afterClose;
        await service.QueueReviewAsync(owner, id, command, default);
        var view = await service.AutomationAsync(owner, id, default);
        Assert.False(view.CanReview);
        Assert.Equal("queued", view.Review?.Status);
        Assert.False(view.Settings.NightlyEnabled);
        Assert.Equal(draft.BudgetUsd, view.Settings.BudgetUsd);
        Assert.Equal(saved.Version + 1, view.Settings.Version);
        var job = await db.Set<PortfolioWorkerJob>().SingleAsync(j => j.PortfolioId == id);
        Assert.Equal(view.Settings.Version, job.Version);
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, command, default));
    }

    [PortfolioSqlFact]
    public async Task ManualReviewWorksWithRecurrenceOffAndOnlyTheOwnerCanChangeSettings()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, false);
        var service = Service(db);
        var current = await service.AutomationAsync(owner, id, default);
        var settings = current.Settings with { NightlyTime = "20:30", NightlyEnabled = false, AutoStart = false };
        var stranger = owner with { PrincipalId = Guid.NewGuid() };
        await Assert.ThrowsAsync<PortfolioError>(() => service.SaveAutomationAsync(stranger, id, settings, default));
        var view = await service.SaveAutomationAsync(owner, id, settings, default);
        Assert.Null(view.NextReview);
        Assert.True(view.CanReview);
        Assert.Equal("20:30", view.Settings.NightlyTime);
        var jobs = Jobs(db);
        Assert.DoesNotContain(await jobs.DiscoverAsync(true, default), w => w.Id == id);
        var queued = await service.QueueReviewAsync(owner, id, new(view.Settings.Version), default);
        Assert.Equal(queued, await service.QueueReviewAsync(owner, id, new(view.Settings.Version), default));
        Assert.Contains(await jobs.DiscoverAsync(true, default), w => w.Id == id);
        Assert.NotNull(await service.ClaimJobAsync(owner, id, true, default));
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        Assert.Null(await service.ClaimJobAsync(owner, id, false, default));
    }

    [Theory]
    [InlineData("2026-03-06T21:00:00Z", "2026-03-09T13:30:00Z", "05:00", "2026-03-06T23:30:00Z")]
    [InlineData("2026-03-09T20:00:00Z", "2026-03-10T13:30:00Z", "05:00", "2026-03-09T23:30:00Z")]
    [InlineData("2026-03-09T10:00:00Z", "2026-03-10T03:45:00Z", "22:00", "2026-03-09T16:30:00Z")]
    [InlineData("2026-03-09T10:00:00Z", "2026-03-10T03:45:00Z", "12:00", null)]
    public void NightlyTimeUsesIstAndMustFallInsideTheClosedWindow(string close, string open, string time, string? expected)
    {
        var due = PortfolioService.ReviewTime(DateTimeOffset.Parse(close), DateTimeOffset.Parse(open), TimeOnly.Parse(time));
        Assert.Equal(expected == null ? (DateTimeOffset?)null : DateTimeOffset.Parse(expected), due);
    }

    [PortfolioSqlFact]
    public async Task MonitorScopesPortfoliosAndStoppingQueuedReviewLeavesRecurrenceIntact()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var other = owner with { PrincipalId = Guid.NewGuid() };
        var unscheduled = await service.CreateAsync(owner, new("Unscheduled", "india", 1000, null, "fixture"), default);
        var view = await service.AutomationAsync(owner, id, default);
        var job = await service.QueueReviewAsync(owner, id, new(view.Settings.Version), default);
        var snapshot = await service.MonitorAsync(owner, "india", default);
        Assert.Equal(2, snapshot.Portfolios.Length);
        Assert.Equal(0, snapshot.Portfolios.Single(p => p.Id == unscheduled.Id).Version);
        Assert.Equal("queued", snapshot.Portfolios.Single(p => p.Id == id).Review?.Status);
        Assert.Empty((await service.MonitorAsync(other, "india", default)).Portfolios);
        Assert.Empty((await service.MonitorAsync(owner, "us", default)).Portfolios);
        await Assert.ThrowsAsync<PortfolioError>(() => service.StopReviewAsync(other, id, job.Id, default));
        await Assert.ThrowsAsync<PortfolioError>(() => service.StopReviewAsync(owner, unscheduled.Id, job.Id, default));
        var stopped = await service.StopReviewAsync(owner, id, job.Id, default);
        Assert.Equal(stopped, await service.StopReviewAsync(owner, id, job.Id, default));
        var monitored = (await service.MonitorAsync(owner, "india", default)).Portfolios.Single(p => p.Id == id);
        Assert.True(monitored.ReviewStopped && monitored.NightlyEnabled);
        Assert.Equal("stopped", monitored.Review?.Status);
        fixture.Clock.Now = view.NextReview!.Value;
        await using var worker = fixture.Open();
        await Jobs(worker).RunAsync(new(owner.TenantId, owner.PrincipalId, id), true, default);
        Assert.Equal(0, providers.Calls);
        Assert.Single(await db.Set<PortfolioActivity>().Where(e => e.PortfolioId == id && e.Kind == "watchlist_review_stopped").ToListAsync());
    }

    [PortfolioSqlFact]
    public async Task ConfirmedForceRunPublishesAgainWithoutDuplicatingAnAttemptOrBuyingAutomaticRetries()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var setup = await service.AutomationAsync(owner, id, default);
        fixture.Clock.Now = setup.NextReview!.Value;
        var work = new PortfolioWork(owner.TenantId, owner.PrincipalId, id);
        providers.SelectEntry = true;
        await using (var first = fixture.Open()) await Jobs(first).RunAsync(work, true, default);
        var original = await db.Set<PortfolioPlan>().AsNoTracking().SingleAsync(p => p.PortfolioId == id && p.Active);
        var initial = await db.Set<PortfolioWorkerJob>().AsNoTracking().SingleAsync(j => j.PortfolioId == id);
        Assert.Equal("completed", initial.Status);
        var command = new ReviewCommand(setup.Settings.Version, TargetSession: Target, ForceAttempt: 1);
        foreach (var invalid in new[] { command with { TargetSession = null }, command with { ForceAttempt = 0 },
            command with { ForceAttempt = 2 }, command with { TargetSession = Target.AddDays(1) } })
            await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, invalid, default));
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(
            owner with { PrincipalId = Guid.NewGuid() }, id, command, default));
        await using var concurrent = fixture.Open();
        var receipts = await Task.WhenAll(service.QueueReviewAsync(owner, id, command, default),
            Service(concurrent).QueueReviewAsync(owner, id, command, default));
        Assert.Equal(receipts[0], receipts[1]);
        Assert.Equal(1, receipts[0].Attempt);
        Assert.NotEqual(initial.Id, receipts[0].Id);
        Assert.Equal("queued", (await service.AutomationAsync(owner, id, default)).Review?.Status);
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, command with { ForceAttempt = 2 }, default));
        Assert.Equal(original.Id, (await db.Set<PortfolioPlan>().AsNoTracking().SingleAsync(p => p.PortfolioId == id && p.Active)).Id);

        providers.SelectEntry = false;
        await using var worker = fixture.Open();
        await using var otherWorker = fixture.Open();
        await Task.WhenAll(Jobs(worker).RunAsync(work, true, default), Jobs(otherWorker).RunAsync(work, true, default));
        db.ChangeTracker.Clear();
        var jobs = await db.Set<PortfolioWorkerJob>().AsNoTracking().Where(j => j.PortfolioId == id)
            .OrderBy(j => j.Attempt).ToArrayAsync();
        Assert.Equal(2, jobs.Length);
        Assert.All(jobs, job =>
        {
            Assert.True(job.Status == "completed", job.Detail);
            Assert.Equal(340000, job.BudgetMicroUsd);
        });
        var active = await db.Set<PortfolioPlan>().SingleAsync(p => p.PortfolioId == id && p.Active);
        Assert.NotEqual(original.Id, active.Id);
        Assert.Equal(2, await db.Set<WatchlistReviewRun>().CountAsync(r => r.PortfolioId == id));
        Assert.Single(await db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == id && i.Status == "active").ToListAsync());
        var history = await service.NightlyRunsAsync(owner, id, null, default);
        Assert.Equal([1, 0], history.Runs.Select(r => r.Job.Attempt));
        Assert.All(history.Runs, run => Assert.Equal(2, run.Telegram?.Total));
        Assert.Equal(jobs[1].Id, Assert.Single((await service.MonitorAsync(owner, "india", default)).Portfolios).Review?.Id);
        Assert.Equal(jobs[1].Id, (await service.QueueReviewAsync(owner, id, command, default)).Id);
        Assert.Equal("already_reviewed", (await service.QueueReviewAsync(owner, id, new(setup.Settings.Version), default)).Status);
        Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
        Assert.Equal(4, providers.Calls);

        var next = command with { ForceAttempt = 2 };
        var retry = await service.QueueReviewAsync(owner, id, next, default);
        providers.WaitForModel = () => Task.FromException(new HttpRequestException("Fixture failure"));
        await using var interrupted = fixture.Open();
        await Jobs(interrupted).RunAsync(work, true, default);
        var replay = await service.QueueReviewAsync(owner, id, next, default);
        Assert.Equal((retry.Id, "failed"), (replay.Id, replay.Status));
        Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
        Assert.Equal(5, providers.Calls);
        Assert.Equal(active.Id, (await db.Set<PortfolioPlan>().AsNoTracking().SingleAsync(p => p.PortfolioId == id && p.Active)).Id);
        Assert.False(await db.Set<PortfolioNotificationPart>().AnyAsync(p => p.EventId == retry.Id));
    }

    [PortfolioSqlFact]
    public async Task NightlyHistoryIsOwnerScopedAndPagesReviewsWithoutTicksOrReplayRows()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, false);
        var service = Service(db);
        Assert.Empty((await service.NightlyRunsAsync(owner, id, null, default)).Runs);
        var other = owner with { PrincipalId = Guid.NewGuid() };
        await Assert.ThrowsAsync<PortfolioError>(() => service.NightlyRunsAsync(other, id, null, default));
        await Assert.ThrowsAsync<PortfolioError>(() => service.NightlyRunsAsync(owner with { TenantId = Guid.NewGuid() }, id, null, default));
        for (var i = 1; i <= 11; i++)
            db.Add(new PortfolioWorkerJob
            {
                Id = Guid.NewGuid(), PortfolioId = id, Kind = "review", Session = Target.AddDays(-i),
                At = fixture.Clock.Now.AddDays(-i), Status = i == 1 ? "failed" : "completed"
            });
        db.Add(new PortfolioWorkerJob
        {
            Id = Guid.NewGuid(), PortfolioId = id, Kind = "tick", Session = Target,
            At = fixture.Clock.Now, CandleEnd = fixture.Clock.Now, Status = "completed"
        });
        await db.SaveChangesAsync();
        var version = (await service.AutomationAsync(owner, id, default)).Settings.Version;
        var queued = await service.QueueReviewAsync(owner, id, new(version), default);
        Assert.Equal(queued, await service.QueueReviewAsync(owner, id, new(version), default));
        var first = await service.NightlyRunsAsync(owner, id, null, default);
        Assert.Equal(10, first.Runs.Length);
        Assert.Equal(queued.Id, first.Runs[0].Job.Id);
        Assert.Equal("queued", first.Runs[0].Job.Status);
        Assert.Equal("failed", first.Runs[1].Job.Status);
        await service.StopReviewAsync(owner, id, queued.Id, default);
        Assert.Equal("stopped", (await service.NightlyRunsAsync(owner, id, null, default)).Runs[0].Job.Status);
        var older = await service.NightlyRunsAsync(owner, id, first.NextBefore, default);
        Assert.Null(older.NextBefore);
        Assert.Equal(Enumerable.Range(0, 12).Select(n => Target.AddDays(-n)),
            first.Runs.Concat(older.Runs).Select(r => r.Job.Session));
        for (var attempt = 1; attempt <= 11; ++attempt)
        {
            var forced = await service.QueueReviewAsync(owner, id, new(version, TargetSession: Target, ForceAttempt: attempt), default);
            await service.StopReviewAsync(owner, id, forced.Id, default);
            db.ChangeTracker.Clear();
        }
        var fresh = await service.NightlyRunsAsync(owner, id, null, default);
        var more = await service.NightlyRunsAsync(owner, id, fresh.NextBefore, default);
        Assert.Equal(Enumerable.Range(0, 12).Reverse(), fresh.Runs.Concat(more.Runs)
            .Where(r => r.Job.Session == Target).Select(r => r.Job.Attempt));
        await Assert.ThrowsAsync<PortfolioError>(() => service.NightlyRunsAsync(owner, id, "2024-01-05:-1", default));
        Assert.Equal(0, providers.Calls);
    }

    [PortfolioSqlFact]
    public async Task StopDuringInferenceFencesTheSecondCallPublicationAndDelivery()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var view = await service.AutomationAsync(owner, id, default);
        fixture.Clock.Now = view.NextReview!.Value;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        providers.WaitForModel = () => { started.TrySetResult(); return release.Task; };
        await using var worker = fixture.Open();
        var run = Jobs(worker).RunAsync(new(owner.TenantId, owner.PrincipalId, id), true, default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var current = Assert.Single((await service.MonitorAsync(owner, "india", default)).Portfolios);
            Assert.Equal("running", current.Review?.Status);
            var live = Assert.Single((await service.NightlyRunsAsync(owner, id, null, default)).Runs);
            Assert.Equal(current.Review, live.Job);
            Assert.Equal("Analyzing candidates", live.Stage);
            Assert.Equal("Swing", live.Model);
            await service.StopReviewAsync(owner, id, current.Review!.Id, default);
        }
        finally { release.TrySetResult(); }
        await run;
        var job = await db.Set<PortfolioWorkerJob>().AsNoTracking().SingleAsync(j => j.PortfolioId == id);
        Assert.Equal("stopped", job.Status);
        Assert.NotNull(job.BudgetMicroUsd);
        Assert.Equal(1, providers.Calls);
        Assert.False(await db.Set<PortfolioPlan>().AnyAsync(p => p.PortfolioId == id));
        Assert.False(await db.Set<PortfolioNotificationPart>().AnyAsync(p => p.PortfolioId == id));
        Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, new(view.Settings.Version), default));
    }

    [PortfolioSqlFact]
    public async Task ScheduledAndManualReviewsShareBudgetAndFanOutOnlyOnce()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, true);
        var service = Service(db);
        var work = new PortfolioWork(owner.TenantId, owner.PrincipalId, id);
        Assert.Null(await service.ClaimJobAsync(owner, id, true, default));
        var view = await service.AutomationAsync(owner, id, default);
        Assert.NotNull(view.NextReview);
        fixture.Clock.Now = view.NextReview!.Value;
        var queued = await service.QueueReviewAsync(owner, id, new(view.Settings.Version), default);
        Assert.Equal("queued", queued.Status);
        await using var second = fixture.Open();
        await Task.WhenAll(Jobs(db).RunAsync(work, true, default), Jobs(second).RunAsync(work, true, default));
        db.ChangeTracker.Clear();
        var job = await db.Set<PortfolioWorkerJob>().SingleAsync(j => j.Id == queued.Id);
        Assert.True(job.Status == "completed", job.Detail);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.StopReviewAsync(owner, id, job.Id, default))).Status);
        Assert.Equal(340000, job.BudgetMicroUsd);
        Assert.Equal(2, providers.Calls);
        Assert.Equal(200, job.InputTokens);
        var prepared = await service.AutomationAsync(owner, id, default);
        Assert.False(prepared.CanReview);
        Assert.Equal(Target, prepared.Review?.Session);
        Assert.Equal(new ReviewDelivery(2, 0, 2, null), prepared.ReviewWindow?.Telegram);
        var reused = await service.QueueReviewAsync(owner, id, new(view.Settings.Version), default);
        Assert.Equal("already_reviewed", reused.Status);
        Assert.NotNull(reused.At);
        Assert.Equal(reused.At, prepared.ReviewWindow?.PublishedAt);
        var parts = await db.Set<PortfolioNotificationPart>().Where(p => p.PortfolioId == id).ToArrayAsync();
        Assert.Equal(2, parts.Length);
        Assert.Equal(parts[0].Message, parts[1].Message);
        Assert.Contains("Nightly review complete", parts[0].Message);
        var sender = new PortfolioNotifications(db, fixture.Clock, keys, providers, NullLogger<PortfolioNotifications>.Instance);
        foreach (var part in parts)
        {
            await sender.DeliverAsync(part.Id, default);
            await sender.DeliverAsync(part.Id, default);
        }
        Assert.Equal(2, providers.Messages.Count);
        Assert.Equal(providers.Messages[0], providers.Messages[1]);
        Assert.Contains(parts, p => p.Status == "uncertain");
        Assert.Contains(parts, p => p.Status == "sent");
        var delivered = await service.AutomationAsync(owner, id, default);
        Assert.Equal(new ReviewDelivery(2, 1, 0, fixture.Clock.Now), delivered.ReviewWindow?.Telegram);
        var history = await service.NightlyRunsAsync(owner, id, null, default);
        Assert.Equal(delivered.ReviewWindow?.Telegram, Assert.Single(history.Runs).Telegram);
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning.AddHours(8);
        var next = await service.AutomationAsync(owner, id, default);
        Assert.True(next.CanReview);
        Assert.Null(next.ReviewWindow?.PublishedAt);
        Assert.Null(next.ReviewWindow?.Telegram);
        Assert.Equal(2, providers.Calls);
    }

    [PortfolioSqlFact]
    public async Task ConcurrentPortfoliosCanEnterIndependentlyWhileAnotherAccountReadIsWaiting()
    {
        await using var db = fixture.Open();
        var first = await SetupAsync(db, true);
        var service = Service(db);
        var settings = (await service.AutomationAsync(owner, first, default)).Settings;
        var second = (await service.CreateAsync(owner, new("Second", "india", 10000m, "", "fixture"), default)).Id;
        await service.SaveAutomationAsync(owner, second, settings with { Version = 0, DestinationIds = [] }, default);
        fixture.Clock.Now = (await service.AutomationAsync(owner, first, default)).NextReview!.Value;
        providers.SelectEntry = true;
        PortfolioWork Work(Guid id) => new(owner.TenantId, owner.PrincipalId, id);
        foreach (var id in new[] { first, second })
        {
            await using var review = fixture.Open();
            await Jobs(review).RunAsync(Work(id), true, default);
            var result = await db.Set<PortfolioWorkerJob>().SingleAsync(j => j.PortfolioId == id);
            Assert.True(result.Status == "completed", result.Detail);
        }
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Providers { WaitForPrice = async () => { started.TrySetResult(); await release.Task; } };
        await using var slowDb = fixture.Open();
        var pending = Jobs(slowDb, slow).RunAsync(Work(first), false, default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var fastDb = fixture.Open();
            await Jobs(fastDb).RunAsync(Work(second), false, default);
            Assert.Equal(1, await db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == second));
            Assert.False(pending.IsCompleted);
        }
        finally { release.TrySetResult(); await pending; }
        await using var replay = fixture.Open();
        await Jobs(replay).RunAsync(Work(first), false, default);
        Assert.Equal(1, await db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == first));
        var activity = await service.ReadActivityAsync(owner, first, null, 5, default);
        var entry = Assert.Single(activity.Days.SelectMany(d => d.Trades));
        Assert.Equal(("entry", 101m), (entry.Kind, entry.Price));
        Assert.False(await db.Set<PortfolioNotificationPart>().AnyAsync(p => p.PortfolioId == second));
        var tick = await db.Set<PortfolioTick>().SingleAsync(t => t.PortfolioId == first);
        var messages = await db.Set<PortfolioNotificationPart>().Where(p => p.EventId == tick.RequestId).ToListAsync();
        Assert.Equal(2, messages.Count);
        Assert.Equal(messages[0].Message, messages[1].Message);
        Assert.Contains("Entries (1)", messages[0].Message);
        Assert.Equal("completed", (await db.Set<PortfolioWorkerJob>().AsNoTracking()
            .SingleAsync(j => j.PortfolioId == first && j.Kind == "tick")).Status);
    }

    [PortfolioSqlFact]
    public async Task StopFencesClaimAndSurvivesRestartUntilNextOpen()
    {
        await using var db = fixture.Open();
        var id = await SetupAsync(db, false);
        var service = Service(db);
        await Assert.ThrowsAsync<PortfolioError>(() => service.DailyAsync(owner, id, new(1), true, default));
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning.AddMinutes(1);
        var setup = (await service.AutomationAsync(owner, id, default)).Settings;
        var running = await service.SaveAutomationAsync(owner, id, setup, default);
        Assert.True(running.Running);
        Assert.Null(await service.ClaimJobAsync(owner, id, false, default));
        await Assert.ThrowsAsync<PortfolioError>(() => service.QueueReviewAsync(owner, id, new(running.Settings.Version), default));
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5);
        var claim = Assert.IsType<WorkerClaim>(await service.ClaimJobAsync(owner, id, false, default));
        var active = Assert.Single((await service.MonitorAsync(owner, "india", default)).Portfolios);
        Assert.NotNull(active.StartedAt);
        Assert.Equal("running", active.Daily?.Status);
        var stopped = await service.DailyAsync(owner, id, new(running.Settings.Version), false, default);
        Assert.True(stopped.StoppedToday && stopped.Settings.AutoStart && stopped.Settings.NightlyEnabled);
        var inactive = Assert.Single((await service.MonitorAsync(owner, "india", default)).Portfolios);
        Assert.True(inactive.StoppedToday);
        Assert.Equal("stopped", inactive.Daily?.Status);
        await using var restarted = fixture.Open();
        var resumed = Service(restarted);
        Assert.Null(await resumed.ClaimJobAsync(owner, id, false, default));
        await Assert.ThrowsAsync<PortfolioError>(() => resumed.RunManualPaperAsync(owner with { Worker = claim }, id,
            new(new BrokerSessions(restarted, keys, fixture.Clock), providers, null!), providers, new(restarted), default));
        var saved = await resumed.SaveAutomationAsync(owner, id, stopped.Settings, default);
        Assert.True(saved.StoppedToday);
        var start = await resumed.DailyAsync(owner, id, new(saved.Settings.Version), true, default);
        Assert.True(start.Running);
        await resumed.DailyAsync(owner, id, new(start.Settings.Version), false, default);
        var next = await db.Set<PortfolioExchangeSession>().Where(s => s.Market == "india" && s.Date > Target)
            .OrderBy(s => s.Date).FirstAsync();
        fixture.Clock.Now = next.Open.AddMinutes(5);
        Assert.Contains(await Jobs(restarted).DiscoverAsync(false, default), w => w.Id == id);
        var nextClaim = Assert.IsType<WorkerClaim>(await resumed.ClaimJobAsync(owner, id, false, default));
        Assert.Equal(next.Date, nextClaim.Session);
        Assert.Equal(next.Open.AddMinutes(5), nextClaim.CandleEnd);
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == id && t.Session == Target));
    }

    private sealed class Providers : HttpMessageHandler, IHttpClientFactory, IKiteSwingCandleClient, IManualYahooCandle, ITelegramTopicTestSender
    {
        public int Calls { get; private set; }
        public bool SelectEntry { get; set; }
        public Func<Task>? WaitForPrice { get; init; }
        public Func<Task>? WaitForModel { get; set; }
        public List<string> Messages { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (WaitForModel != null) await WaitForModel();
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var input = JsonSerializer.Deserialize<JsonElement>(body.GetProperty("input").GetString()!);
            var ranking = input.TryGetProperty("rows", out _);
            PortfolioPick[] picks = [];
            if (!ranking && SelectEntry)
            {
                var candidate = input.GetProperty("candidates")[0];
                picks = [new(candidate.GetProperty("ticker").GetString(), 80, "Fixture selection", 100, 102,
                    candidate.GetProperty("confirmedSwingLows").EnumerateObject().First().Name, 10,
                    new("Setup", "Confirmation", "Invalidation", "Priority"))];
            }
            var text = ranking
                ? JsonSerializer.Serialize(new { finalists = new[] { input.GetProperty("rows")[0][0].GetString() } })
                : JsonSerializer.Serialize(new
                {
                    snapshotId = input.GetProperty("snapshotId"), portfolioId = input.GetProperty("portfolioId"),
                    targetSession = Target, watchlist = picks,
                    reviews = input.GetProperty("pending").EnumerateArray().Select(p => new WatchlistReviewDecision(
                        p.GetProperty("watchItemId").GetGuid(), p.GetProperty("ticker").GetString()!,
                        "review_unavailable", "Fixture review")),
                    priority = picks.Select(p => p.Ticker)
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                status = "completed", model = "gpt-5-mini", usage = new { input_tokens = 100, output_tokens = 20 },
                output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text } } } }
            }) };
        }
        public Task SendFormattedAsync(string token, long chat, int thread, TelegramFormattedMessage message, CancellationToken ct)
        {
            Assert.Equal("test", token);
            Assert.NotEmpty(message.Entities);
            Messages.Add(message.Text);
            return chat == -10042 ? Task.FromException(new PortfolioError(502, "Unconfirmed")) : Task.CompletedTask;
        }
        public async Task<decimal?> ReadCloseAsync(string key, string token, string symbol, DateTimeOffset end, CancellationToken ct)
        {
            Assert.Equal(("test", "token"), (key, token));
            if (WaitForPrice != null) await WaitForPrice();
            return 101;
        }
        public decimal? IndexPrice { get; set; }
        public List<(string, string, DateTimeOffset)> IndexReads { get; } = [];
        public Task<decimal?> ReadAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct)
        {
            IndexReads.Add((market, ticker, end));
            return Task.FromResult(IndexPrice);
        }
        public Task TestAsync(string token, long chat, int thread, CancellationToken ct) => throw new NotSupportedException();
        public Task SendPrivateAsync(string token, long chat, string text, CancellationToken ct) => throw new NotSupportedException();
        public Task SendWatchlistAsync(string token, long chat, int thread, string text, CancellationToken ct) => throw new NotSupportedException();
    }
}
