using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class ScalpSqlTests
{
    private sealed class RecordingTopicSender : ITelegramTopicTestSender
    {
        public List<TelegramFormattedMessage> Formatted { get; } = [];
        public Task TestAsync(string botToken, long chat, int thread, CancellationToken ct) => throw new NotSupportedException();
        public Task SendFormattedAsync(string botToken, long chat, int thread, TelegramFormattedMessage message, CancellationToken ct)
        {
            Formatted.Add(message);
            return Task.CompletedTask;
        }
    }

    private static readonly DateOnly Day = new(2026, 12, 18);
    private readonly PortfolioActor owner = new(Guid.NewGuid(), Guid.NewGuid());
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Portfolios:AllowYahooFills"] = "true" }).Build();

    private sealed class Fixtures(SwingPortfolioPaperFlowFixture.MutableClock? clock = null) : HttpMessageHandler, IScalpFeed, IHistoricalOptionFeed, IHttpClientFactory
    {
        public int Calls;
        public int Reads;
        public int OptionReads;
        public Guid? OptionAccount;
        public bool Flat;
        public bool MissingHistory;
        public bool InterruptAfterEntry;
        public Task? WaitForStop;
        public Func<int, DateTimeOffset, Task<MarketHistory>>? QqqHistory;
        public Func<Task>? BeforeResponse;
        private readonly TaskCompletionSource reviewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(this, false);

        public Task<OptionHistory> ReadOptionAsync(PortfolioActor actor, Guid accountId, Guid version, DateOnly session,
            decimal entrySpot, string right, CancellationToken ct)
        {
            OptionReads++;
            if (OptionAccount == null) throw new PortfolioError(409, "Option history unavailable.");
            Assert.Equal(OptionAccount, accountId);
            Assert.Equal("CE", right);
            Assert.Equal(1020, entrySpot);
            var contract = new OptionContract("zerodha", "NIFTY_TEST", "42", session.AddDays(4), 1000, right, 65, .05m);
            var at = FeedHours.For("india", session).Open.AddMinutes(16);
            var bar = new MinuteBar(at, 91, 95, 80, 81) { Volume = 650 };
            return Task.FromResult(new OptionHistory(contract, new Dictionary<DateTimeOffset, MinuteBar> { [at] = bar }));
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.False(body.TryGetProperty("tools", out _));
            var snapshot = JsonDocument.Parse(body.GetProperty("input").GetString()!).RootElement;
            if (BeforeResponse != null) await BeforeResponse();
            var india = snapshot.TryGetProperty("asof_ist", out _);
            Assert.Equal(india ? 10m : .20m, snapshot.GetProperty("pullback_displacement_points").GetDecimal());
            var policy = india ? "NSE-R5" : "QQQ-R2";
            Assert.Contains(policy, body.GetProperty("instructions").GetString());
            if (india)
            {
                Assert.Equal(50m, snapshot.GetProperty("fixed_target_points").GetDecimal());
                Assert.False(snapshot.TryGetProperty("target_2r_reference", out _));
            }
            else
            {
                Assert.False(snapshot.TryGetProperty("fixed_target_points", out _));
                var points = snapshot.GetProperty("closed_points").GetDecimal();
                Assert.Equal(1.50m + points, snapshot.GetProperty("daily_loss_room").GetDecimal());
                Assert.Equal(4.50m - points, snapshot.GetProperty("daily_profit_room").GetDecimal());
            }
            var answer = new
            {
                policy, decision = "APPROVE", side = snapshot.GetProperty("eligible").GetString(),
                confidence = 63, market_condition = "TRENDING", entry_quality = "FAIR", stop_quality = "VALID",
                reason = "Aligned pullback."
            };
            reviewed.TrySetResult();
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    model = "gpt-6.3-astra", status = "completed", usage = new { input_tokens = 200, output_tokens = 35 },
                    output = new[] { new { type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = JsonSerializer.Serialize(answer) } } } }
                })
            };
        }

        public Task<MarketHistory> HistoryAsync(PortfolioActor actor, string market, Guid? accountId, DateOnly date,
            DateTimeOffset asOf, CancellationToken ct)
        {
            Reads++;
            if (MissingHistory) throw new PortfolioError(409, "Minute history unavailable.");
            if (clock == null) Assert.Null(accountId);
            else Assert.NotNull(accountId);
            if (market == "us" && QqqHistory != null) return QqqHistory(Reads, asOf);
            var hours = FeedHours.For(market, date);
            decimal P(int n) => market == "india" ? n : 500m + (n - 1000) * .02m;
            var bars = Enumerable.Range(0, (int)(hours.Close - hours.Open).TotalMinutes).Select(i =>
            {
                var at = hours.Open.AddMinutes(i);
                MinuteBar Bar(int o, int h, int l, int c) => new(at, P(o), P(h), P(l), P(c));
                if (Flat || i < 5) return Bar(1000, 1001, 999, 1000);
                if (i < 10) return Bar(1010, 1016, 1009, 1015);
                if (i < 15) return Bar(1010, 1021, 985, 1020);
                if (i == 16) return Bar(1020, 1021, 995, 1000);
                return i == 15 ? Bar(1020, 1021, 1019, 1020) : Bar(1000, 1001, 999, 1000);
            }).ToArray();
            return Task.FromResult(new MarketHistory(hours.Open, hours.Close, Enumerable.Range(960, 40).Select(P).ToArray(),
                bars.Where(b => b.Start.AddMinutes(1) <= asOf).ToArray(), "fixture"));
        }

        public async IAsyncEnumerable<SpotTick> StreamAsync(PortfolioActor actor, Guid accountId, DateOnly session,
            Func<OptionContract?> held, [EnumeratorCancellation] CancellationToken ct)
        {
            Assert.NotNull(clock);
            var at = FeedHours.For("india", session).Open.AddMinutes(15);
            var contract = new OptionContract("sahi", "NIFTY_TEST", "42", session, 1000, "CE", 65, .05m);
            if (held() == null)
            {
                clock.Now = at;
                yield return new(1020, at, at, []);
                await reviewed.Task.WaitAsync(ct);
                await Task.Delay(100, ct);
                var entry = clock.Now = at.AddSeconds(1);
                yield return new(1020, entry, entry, [new(contract, 90, 65, 91, 65, entry, entry)]);
                if (InterruptAfterEntry) throw new PortfolioError(503, "Fixture spot stream lost.");
                if (WaitForStop != null) await WaitForStop.WaitAsync(ct);
            }
            else Assert.Equal(contract, held());
            var exit = clock.Now = at.AddSeconds(InterruptAfterEntry ? 16 : WaitForStop != null ? 5 : 2);
            yield return new(WaitForStop != null ? 1015 : 995, exit, exit, [new(contract, 81, 65, 82, 65, exit, exit)]);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [PortfolioSqlFact]
    public Task DailyRunnerFencesACompetingWorkerAndBooksBothIndiaCashLegs() => DailyAndReplay(false);

    [PortfolioSqlFact]
    public Task OpenTradeInterruptionAndRecoverySurviveCheckpointAndReplay() => DailyAndReplay(true);

    [PortfolioSqlFact]
    public Task OwnerCanStopAPausedPositionAndReplayTheExitWithoutReopening() => DailyAndReplay(false, true);

    [PortfolioSqlFact]
    public async Task ExplicitQqqRestartResumesTheSameLedgerAndRecordedPlaybackCrossesTheStop()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        var hours = FeedHours.For("us", Day);
        fixture.Clock.Now = hours.Open.AddMinutes(14);
        await using var db = fixture.Open();
        await using var controls = fixture.Open();
        var worker = new PortfolioService(db, fixture.Clock, config);
        var api = new PortfolioService(controls, fixture.Clock, config);
        var model = ReviewModel();
        db.Add(model);
        await db.SaveChangesAsync();
        var book = await api.CreateAsync(owner, new("Restart", "us", 0, "", null, ScalpSession.Strategy), default);
        await api.ConfigureScalpingAsync(owner, book.Id, new(0, null, 1, model.Id, 1, 2, true, []), default);
        var work = new ScalpWork(owner, book.Id, false);
        var feed = new Fixtures();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var first = worker.RunScalpAsync(work, feed, keys, feed, ct);
        var daily = controls.Set<ScalpRun>().AsNoTracking().Where(r => r.PortfolioId == book.Id && !r.Simulation);
        while (!first.IsCompleted && !await daily.AnyAsync(r => r.LastObservation != null, ct))
            await Task.Delay(40, ct);
        fixture.Clock.Now = hours.Open.AddMinutes(15).AddSeconds(3);
        while (!first.IsCompleted && !await controls.Set<ScalpReview>().AnyAsync(r => r.PortfolioId == book.Id && r.Answer != null, ct))
            await Task.Delay(40, ct);
        var waitingMinute = fixture.Clock.Now = hours.Open.AddMinutes(16).AddSeconds(3);
        while (!first.IsCompleted && !await daily.AnyAsync(r => r.LastObservation >= waitingMinute, ct))
            await Task.Delay(40, ct);
        fixture.Clock.Now = hours.Open.AddMinutes(17).AddSeconds(2);
        while (!first.IsCompleted && !await daily.AnyAsync(r => r.Points != 0, ct))
            await Task.Delay(40, ct);
        controls.ChangeTracker.Clear();
        var initial = await api.ScalpingAsync(owner, book.Id, ct);
        await api.ScalpControlAsync(owner, book.Id, initial.Settings!.Version, ScalpControl.Stop, ct);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(3);
        await first.WaitAsync(ct);
        var stopped = await api.ScalpingAsync(owner, book.Id, ct);
        var original = stopped.Today!.Run;
        Assert.Equal("stopped", original.Status);
        Assert.Null(original.RestartBlocker);
        Assert.True(original.SpentUsd > 0 && original.Points < 0);
        Assert.Equal(1, original.Entries);
        Assert.DoesNotContain(await worker.DiscoverScalpsAsync(false, ct), w => w.PortfolioId == book.Id);
        var version = stopped.Settings!.Version;
        await Assert.ThrowsAsync<PortfolioError>(() => api.ScalpControlAsync(owner, book.Id, version - 1, ScalpControl.Restart, ct));
        await Assert.ThrowsAsync<PortfolioError>(() => api.ScalpControlAsync(owner with { PrincipalId = Guid.NewGuid() },
            book.Id, version, ScalpControl.Restart, ct));
        fixture.Clock.Now = hours.Close.AddMinutes(-21);
        var pending = await api.ScalpControlAsync(owner, book.Id, version, ScalpControl.Restart, ct);
        Assert.Equal("restarting", pending.Today!.Run.Status);
        Assert.Null(pending.StopRequestedAt);
        await Assert.ThrowsAsync<PortfolioError>(() => api.ScalpControlAsync(owner, book.Id,
            pending.Settings!.Version, ScalpControl.Restart, ct));
        var canceled = await api.ScalpControlAsync(owner, book.Id, pending.Settings!.Version, ScalpControl.Stop, ct);
        Assert.Equal("stopped", canceled.Today!.Run.Status);
        Assert.DoesNotContain(await worker.DiscoverScalpsAsync(false, ct), w => w.PortfolioId == book.Id);
        pending = await api.ScalpControlAsync(owner, book.Id, canceled.Settings!.Version, ScalpControl.Restart, ct);
        db.ChangeTracker.Clear();
        Assert.Single(await worker.DiscoverScalpsAsync(false, ct), w => w.PortfolioId == book.Id);
        var fresh = new Fixtures();
        feed.QqqHistory = async (_, asOf) =>
        {
            var history = await fresh.HistoryAsync(owner, "us", null, Day, asOf, ct);
            fixture.Clock.Now = hours.Close.AddMinutes(-20).AddSeconds(3);
            return history with { Source = "Alpaca (iex)" };
        };
        await worker.RunScalpAsync(work, feed, keys, feed, ct);
        var result = (await api.ScalpingAsync(owner, book.Id, ct)).Today!;
        Assert.Equal("completed", result.Run.Status);
        Assert.Equal(original.Id, result.Run.Id);
        Assert.Equal(original.SpentUsd, result.Run.SpentUsd);
        Assert.Equal(original.Points, result.Run.Points);
        Assert.Equal(original.Entries, result.Run.Entries);
        Assert.Equal((1.50m, 4.50m), (result.LossLimit, result.ProfitLimit));
        Assert.Equal(370, result.Bars.Length);
        Assert.StartsWith("Alpaca (iex)", result.Run.Source);
        Assert.Single(result.Events, e => e.Kind == "restart");
        Assert.Single(result.Events, e => e.Kind == "review");
        Assert.Single(await daily.ToListAsync(ct));
        Assert.Equal(1, feed.Calls);
        await Assert.ThrowsAsync<PortfolioError>(() => api.ScalpControlAsync(owner, book.Id,
            pending.Settings!.Version, ScalpControl.Restart, ct));
        fixture.Clock.Now = hours.Close.AddMinutes(1);
        var sim = await api.SimulateAsync(owner, book.Id, new(Guid.NewGuid(), Day, pending.Settings!.Version,
            model.Id, 1, null, false), ct);
        var reads = feed.Reads;
        db.ChangeTracker.Clear();
        await worker.RunScalpAsync(work with { Simulation = true }, feed, keys, feed, ct);
        var playback = await api.ScalpRunAsync(owner, book.Id, sim, true, ct);
        Assert.Equal("completed", playback.Run.Status);
        Assert.Equal(result.Bars, playback.Bars);
        Assert.Equal(result.Run.Points, playback.Run.Points);
        Assert.Equal((result.LossLimit, result.ProfitLimit), (playback.LossLimit, playback.ProfitLimit));
        Assert.Equal(result.Events.Select(e => e.Kind), playback.Events.Select(e => e.Kind));
        Assert.Equal((reads, 1), (feed.Reads, feed.Calls));
    }

    [PortfolioSqlFact]
    public async Task QqqRetriesWithinTheEntryWindowAndRecordsProviderChangesForOfflinePlayback()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        var hours = FeedHours.For("us", Day);
        fixture.Clock.Now = hours.Close.AddMinutes(-22);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var model = ReviewModel();
        db.Add(model);
        await db.SaveChangesAsync();
        config["Portfolios:Scalping:Alpaca:Enabled"] = "true";
        config["Portfolios:AllowYahooFills"] = "false";
        var book = await service.CreateAsync(owner, new("QQQ", "us", 0, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, book.Id, new(0, null, 1, model.Id, 1, 2, true, []), default);
        config["Portfolios:AllowYahooFills"] = "true";
        var feed = new Fixtures
        {
            QqqHistory = (read, asOf) =>
            {
                if (read == 1) fixture.Clock.Now = hours.Close.AddMinutes(-21).AddSeconds(2);
                if (read == 2)
                {
                    fixture.Clock.Now = asOf.AddSeconds(6);
                    return Task.FromException<MarketHistory>(new PortfolioError(503, "Minute not published yet."));
                }
                if (read == 3) fixture.Clock.Now = hours.Close.AddMinutes(-20).AddSeconds(3);
                var bars = Enumerable.Range(0, (int)(asOf - hours.Open).TotalMinutes)
                    .Select(i => new MinuteBar(hours.Open.AddMinutes(i), 500, 500, 500, 500)).ToArray();
                var source = read == 3 ? "Yahoo fallback (Alpaca QQQ minutes incomplete)" : "Alpaca (iex)";
                return Task.FromResult(new MarketHistory(hours.Open, hours.Close, Enumerable.Repeat(500m, 78).ToArray(),
                    bars, source));
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var work = new ScalpWork(owner, book.Id, false);
        await service.RunScalpAsync(work, feed, keys, feed, timeout.Token);
        var daily = await service.ScalpingAsync(owner, book.Id, timeout.Token);
        var result = daily.Today!;
        Assert.Equal("completed", result.Run.Status);
        Assert.StartsWith("Alpaca (iex)", result.Run.Source);
        Assert.Equal(370, result.Bars.Length);
        Assert.Equal(4, feed.Reads);
        Assert.DoesNotContain(result.Events, e => e.Kind == "alert");
        var sources = result.Events.Where(e => e.Kind == "feed").ToArray();
        Assert.Equal(3, sources.Length);
        Assert.Contains("Yahoo fallback", sources[1].Detail);
        Assert.All(sources, e => Assert.Null(e.Message));
        fixture.Clock.Now = hours.Close.AddMinutes(1);
        var id = await service.SimulateAsync(owner, book.Id, new(Guid.NewGuid(), Day, daily.Settings!.Version,
            model.Id, 1, null, false), timeout.Token);
        db.ChangeTracker.Clear();
        await service.RunScalpAsync(work with { Simulation = true }, feed, keys, feed, timeout.Token);
        var replay = await service.ScalpRunAsync(owner, book.Id, id, true, timeout.Token);
        Assert.Equal("completed", replay.Run.Status);
        Assert.Equal(sources, replay.Events.Where(e => e.Kind == "feed"));
        Assert.Equal(result.Bars, replay.Bars);
        Assert.Equal(4, feed.Reads);
    }

    [PortfolioSqlFact]
    public async Task StoppingFlatQqqSurvivesWorkerRecoveryWithoutAFeedAndExpiresNextSession()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        fixture.Clock.Now = FeedHours.For("us", Day).Open.AddMinutes(20);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var model = ReviewModel();
        db.Add(model);
        await db.SaveChangesAsync();
        var portfolio = await service.CreateAsync(owner, new("QQQ", "us", 0, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, portfolio.Id, new(0, null, 1, model.Id, 1, 2, true, []), default);
        var work = new ScalpWork(owner, portfolio.Id, false);
        var feed = new Fixtures { MissingHistory = true };
        await service.RunScalpAsync(work, feed, keys, feed, default);
        db.ChangeTracker.Clear();
        var before = await service.ScalpingAsync(owner, portfolio.Id, default);
        Assert.Equal("attention", before.Today!.Run.Status);
        var version = before.Settings!.Version;
        await Assert.ThrowsAsync<PortfolioError>(() => service.ScalpControlAsync(owner with { PrincipalId = Guid.NewGuid() },
            portfolio.Id, version, ScalpControl.Stop, default));
        var pending = await service.ScalpControlAsync(owner, portfolio.Id, version, ScalpControl.Stop, default);
        Assert.Equal("stopping", pending.Today!.Run.Status);
        Assert.False(pending.Running);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(15);
        db.ChangeTracker.Clear();
        await service.RunScalpAsync(work, feed, keys, feed, default);
        var stopped = await service.ScalpingAsync(owner, portfolio.Id, default);
        Assert.Equal("stopped", stopped.Today!.Run.Status);
        Assert.Single(stopped.Today.Events, e => e.Kind == "summary");
        Assert.DoesNotContain(stopped.Today.Events, e => e.Kind is "entry" or "exit");
        Assert.Equal(1, feed.Reads);
        Assert.Equal(0, feed.Calls);
        Assert.DoesNotContain(await service.DiscoverScalpsAsync(false, default), w => w.PortfolioId == portfolio.Id);
        fixture.Clock.Now = FeedHours.For("us", Day.AddDays(3)).Open.AddMinutes(1);
        Assert.Null((await service.ScalpingAsync(owner, portfolio.Id, default)).StopRequestedAt);
        Assert.Contains(await service.DiscoverScalpsAsync(false, default), w => w.PortfolioId == portfolio.Id);
    }

    private PortfolioModel ReviewModel()
    {
        var model = new PortfolioModel
        {
            Id = Guid.NewGuid(), Name = "Astra", Deployment = "gpt-6.3-astra", TenantId = owner.TenantId,
            Endpoint = "https://fixture.openai.azure.com/openai/v1/responses", Version = 1, Enabled = true,
            InputRate = 8, OutputRate = 40, ContextTokens = 64000, OutputTokens = 4096
        };
        model.ProtectedKey = PortfolioProtection.Model(keys, model).Protect("fixture");
        return model;
    }

    private async Task DailyAndReplay(bool interrupt, bool stop = false)
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        fixture.Clock.Now = FeedHours.For("india", Day).Open.AddMinutes(15).AddSeconds(-1);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var accounts = new BrokerSessions(db, keys, fixture.Clock);
        var account = await accounts.ConfigureAsync(owner, null, new("zerodha", "Daily", "test", "fixture", false), default);
        await accounts.ConnectAsync(await accounts.GetAsync(owner, account.Id, default),
            new("Daily", "fixture", fixture.Clock.Now.AddDays(1)), default);
        var model = ReviewModel();
        db.Add(model);
        await db.SaveChangesAsync();
        var book = await service.CreateAsync(owner, new("Daily", "india", 50000, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, book.Id, new(0, account.Id, 1, model.Id, 1, 2, true, []), default);
        var work = Assert.Single(await service.DiscoverScalpsAsync(false, default), w => w.PortfolioId == book.Id);
        db.ChangeTracker.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new Fixtures(fixture.Clock) { InterruptAfterEntry = interrupt, WaitForStop = stop ? release.Task : null };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if (interrupt)
        {
            await service.RunScalpAsync(work, feed, keys, feed, timeout.Token);
            db.ChangeTracker.Clear();
            var interrupted = (await service.ScalpingAsync(owner, book.Id, default)).Today!;
            Assert.Equal("attention", interrupted.Run.Status);
            Assert.Equal("Fixture spot stream lost.", interrupted.Run.Error);
            Assert.Single(interrupted.Events, e => e.Kind == "alert");
            fixture.Clock.Now = fixture.Clock.Now.AddSeconds(14);
        }
        var daily = service.RunScalpAsync(work, feed, keys, feed, timeout.Token);
        await using var observer = fixture.Open();
        var rival = new PortfolioService(observer, fixture.Clock, config);
        try
        {
            if (stop)
            {
                while (!daily.IsCompleted && !await observer.Set<ScalpRun>().AnyAsync(r =>
                    r.PortfolioId == book.Id && r.OpenTrade, timeout.Token))
                    await Task.Delay(40, timeout.Token);
                var versionBefore = (await rival.ScalpingAsync(owner, book.Id, timeout.Token)).Settings!.Version;
                var paused = await rival.ScalpControlAsync(owner, book.Id, versionBefore, ScalpControl.Pause, timeout.Token);
                Assert.Null(paused.StopRequestedAt);
                Assert.False(paused.Running);
                await Assert.ThrowsAsync<PortfolioError>(() => rival.ScalpControlAsync(owner, book.Id, versionBefore,
                    ScalpControl.Stop, timeout.Token));
                var stopping = await rival.ScalpControlAsync(owner, book.Id, paused.Settings!.Version,
                    ScalpControl.Stop, timeout.Token);
                Assert.NotNull(stopping.StopRequestedAt);
                Assert.True(stopping.Settings!.AutoStart);
                await Assert.ThrowsAsync<PortfolioError>(() => rival.ScalpControlAsync(owner, book.Id, stopping.Settings.Version,
                    ScalpControl.Start, timeout.Token));
                fixture.Clock.Now = fixture.Clock.Now.AddSeconds(2);
                while (!daily.IsCompleted && !await observer.Set<ScalpRun>().AnyAsync(r =>
                    r.PortfolioId == book.Id && r.Status == "stopping" && r.Active && r.OpenTrade, timeout.Token))
                    await Task.Delay(40, timeout.Token);
                release.SetResult();
                await daily.WaitAsync(timeout.Token);
                Assert.DoesNotContain(await rival.DiscoverScalpsAsync(false, timeout.Token), w => w.PortfolioId == book.Id);
            }
            while (!daily.IsCompleted && !await observer.Set<ScalpRun>().AnyAsync(r =>
                r.PortfolioId == book.Id && r.Points != 0, timeout.Token))
                await Task.Delay(40, timeout.Token);
            await rival.RunScalpAsync(work, feed, keys, feed, timeout.Token);
            var dashboard = await rival.ScalpingAsync(owner, book.Id, timeout.Token);
            var run = Assert.IsType<ScalpRunView>(dashboard.Today);
            Assert.Equal(stop ? -5 : -25, run.Run.Points);
            if (stop)
            {
                Assert.Equal("stopped", run.Run.Status);
                Assert.False(dashboard.Running);
                Assert.Contains("Stopped by owner", Assert.Single(run.Events, e => e.Kind == "exit").Message);
                Assert.Single(run.Events, e => e.Kind == "summary");
            }
            if (interrupt)
            {
                Assert.Equal("locked", run.Run.Status);
                Assert.Null(run.Run.Error);
                Assert.Single(run.Events, e => e.Kind == "recovery");
            }
            Assert.Equal(1070m, Assert.Single(run.Events, e => e.Kind == "entry").Target);
            var entryMessage = Assert.Single(run.Events, e => e.Kind == "entry").Message!;
            Assert.StartsWith("**PAPER | NIFTY 50 | ENTRY**\n18 Dec 2026, 09:30:01 IST", entryMessage);
            Assert.Contains("**BUY NIFTY 1000 CE (CALL)**", entryMessage);
            Assert.Contains("Premium (ask): INR 91.00", entryMessage);
            Assert.Contains("Pullback: EMA21", entryMessage);
            Assert.Contains("**SELL NIFTY 1000 CE (CALL)**", Assert.Single(run.Events, e => e.Kind == "exit").Message);
            Assert.Equal(-650, run.Run.Gross);
            Assert.Equal(50000 + run.Run.Net, run.Cash);
            Assert.Equal(1, feed.Calls);
            Assert.Equal(3, await observer.Set<PortfolioCashEntry>().CountAsync(x => x.PortfolioId == book.Id));
            Assert.Equal(run.Cash, (await rival.ListAsync(owner, default)).Single().Cash);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await daily; } catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
        // Restart after the session. Recover the remaining indicator bars without buying late reviews.
        fixture.Clock.Now = FeedHours.For("india", Day).Close.AddMinutes(1);
        db.ChangeTracker.Clear();
        await service.RunScalpAsync(work, feed, keys, feed, default);
        var finished = (await service.ScalpingAsync(owner, book.Id, default)).Today!;
        Assert.True(finished.Run.Status == (stop ? "stopped" : "completed"), finished.Run.Error);
        Assert.Null(finished.Run.Error);
        await accounts.DisconnectAsync(owner, account.Id, false, default);
        var reads = feed.Reads;
        var version = (await service.ScalpingAsync(owner, book.Id, default)).Settings!.Version;
        var id = await service.SimulateAsync(owner, book.Id, new(Guid.NewGuid(), Day, version, model.Id, 1, null, false), default);
        db.ChangeTracker.Clear();
        await service.RunScalpAsync(work with { Simulation = true }, feed, keys, feed, default);
        var replay = await service.ScalpRunAsync(owner, book.Id, id, true, default);
        Assert.True(replay.Run.Status == "completed", replay.Run.Error);
        Assert.Equal(reads, feed.Reads);
        Assert.Equal(1, feed.Calls);
        Assert.Equal(0, feed.OptionReads);
        Assert.False(Assert.Single(finished.Events, e => e.Kind == "review").Reused);
        Assert.True(Assert.Single(replay.Events, e => e.Kind == "review").Reused);
        Assert.Equal(finished.Events.Select(e => e with { Message = null, Reused = null }),
            replay.Events.Select(e => e with { Message = null, Reused = null }));
        Assert.Equal(finished.Cash, replay.Cash);
        var decisions = await db.Set<LiveDecision>().Where(d => d.RunId == finished.Run.Id || d.RunId == id).ToListAsync();
        var decision = Assert.Single(decisions);
        Assert.Equal(finished.Run.Id, decision.RunId);
        Assert.Equal(65, decision.LotSize);
        Assert.Equal(1000m, decision.Strike);
        var viewer = new PortfolioActor(owner.TenantId, Guid.NewGuid()) { ApplicationRole = "User" };
        var shared = await service.ScalpingAsync(viewer, book.Id, default);
        Assert.Null(shared.Settings);
        Assert.Null(shared.DefaultAccount);
        Assert.Equal(finished.Run.Points, shared.Today!.Run.Points);
        Assert.All(shared.Today.Events, e => Assert.Null(e.Message));
        Assert.Empty((await service.ScalpRunAsync(viewer, book.Id, id, true, default)).Deliveries);
        Assert.True((await service.MonitorAsync(viewer, "india", default)).ReadOnly);
        await Assert.ThrowsAsync<PortfolioError>(() => service.ScalpControlAsync(viewer, book.Id, version, ScalpControl.Start, default));
        if (interrupt)
        {
            var recorded = ScalpSession.Read((await db.Set<ScalpRun>().AsNoTracking().SingleAsync(r => r.Id == id)).State);
            Assert.True(recorded.DayLocked);
            Assert.False(recorded.Interrupted);
            Assert.Contains("gap during an open trade", replay.Events[^1].Message);
        }
        Assert.Equal(3, await observer.Set<PortfolioCashEntry>().CountAsync(x => x.PortfolioId == book.Id));
    }

    [PortfolioSqlFact]
    public async Task FailedHttpReviewsKeepSafeStatusAndReservationWithoutRetryOnReplay()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        fixture.Clock.Now = FeedHours.For("us", Day).Close.AddMinutes(1);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var model = ReviewModel();
        db.Add(model);
        await db.SaveChangesAsync();
        var book = await service.CreateAsync(owner, new("QQQ", "us", 0, "", null, ScalpSession.Strategy), default);
        var settings = await service.ConfigureScalpingAsync(owner, book.Id, new(0, null, 1, model.Id, 1, 2, false, []), default);
        var feed = new Fixtures
        {
            BeforeResponse = () => throw new HttpRequestException("private-provider-message", null, HttpStatusCode.TooManyRequests)
        };
        async Task<ScalpRunView> Run(decimal? budget)
        {
            var id = await service.SimulateAsync(owner, book.Id,
                new(Guid.NewGuid(), Day, settings.Settings!.Version, model.Id, 1, budget, false), default);
            db.ChangeTracker.Clear();
            await service.RunScalpAsync(new(owner, book.Id, true), feed, keys, feed, default);
            return await service.ScalpRunAsync(owner, book.Id, id, true, default);
        }
        var first = await Run(2);
        Assert.Equal("completed", first.Run.Status);
        Assert.Equal(0, first.Run.Entries);
        var receipts = await db.Set<ScalpReview>().Where(r => r.RunId == first.Run.Id).ToListAsync();
        Assert.NotEmpty(receipts);
        Assert.Equal(receipts.Count, feed.Calls);
        Assert.All(receipts, r =>
        {
            Assert.Equal(r.Reserved, r.Charged);
            Assert.Contains("HTTP 429", r.Failure);
            Assert.Contains("billing unconfirmed", r.Failure);
            Assert.DoesNotContain("private-provider-message", r.Failure);
        });
        Assert.Contains($"{receipts.Count} failed", first.Events[^1].Message);
        Assert.DoesNotContain("private-provider-message", JsonSerializer.Serialize(first));
        Assert.All(first.Events.Where(e => e.Decision == "failed"), e => Assert.Contains("REVIEW FAILED", e.Message));
        var replay = await Run(null);
        Assert.Equal("completed", replay.Run.Status);
        Assert.Equal(0, replay.Run.SpentUsd);
        Assert.Equal(receipts.Count, feed.Calls);
        Assert.Equal(receipts.Count, replay.Events.Count(e => e.Decision == "failed" && e.Reused == true));
    }

    [PortfolioSqlFact]
    public async Task SimulationUsesOwnerDefaultAndMatchingReceiptsWithoutChangingPaperOrResending()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        fixture.Clock.Now = DateTimeOffset.Parse("2026-12-19T03:30:00Z");
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var accountService = new BrokerSessions(db, keys, fixture.Clock);
        async Task<Guid> Account(string name)
        {
            var acc = await accountService.ConfigureAsync(owner, null, new("zerodha", name, "test", "fixture", false), default);
            await accountService.ConnectAsync(await accountService.GetAsync(owner, acc.Id, default),
                new(name, "fixture", fixture.Clock.Now.AddDays(1)), default);
            return acc.Id;
        }
        var data = await Account("Historical");
        var daily = await Account("Daily");
        var model = new PortfolioModel
        {
            Id = Guid.NewGuid(), Name = "Test Astra", Deployment = "gpt-6.3-astra", TenantId = owner.TenantId,
            Endpoint = "https://fixture.openai.azure.com/openai/v1/responses", Version = 1, Enabled = true,
            InputRate = 8, OutputRate = 40, ContextTokens = 64000, OutputTokens = 4096
        };
        model.ProtectedKey = PortfolioProtection.Model(keys, model).Protect("fixture");
        var bot = new PortfolioBot { TenantId = owner.TenantId, Version = 1 };
        bot.ProtectedToken = PortfolioProtection.Bot(keys, bot).Protect("fixture");
        db.AddRange(model, bot);
        await db.SaveChangesAsync();
        var topic = new PortfolioDestination { Id = Guid.NewGuid(), TenantId = owner.TenantId, BotVersion = 1,
            Name = "Simulation", ChatId = -10042, ThreadId = 7, Version = 1, Enabled = true };
        db.Add(topic);
        await db.SaveChangesAsync();
        var feed = new Fixtures();
        var book = await service.CreateAsync(owner, new("India", "india", 50000, "", null, ScalpSession.Strategy), default);
        var setup = await service.ConfigureScalpingAsync(owner, book.Id,
            new(0, daily, 1, model.Id, 1, 2, false, [topic.Id]), default);
        Assert.Equal("Historical", setup.DefaultAccount);
        Assert.Equal(daily, setup.Settings!.AccountId);
        var request = new SimulationRequest(Guid.NewGuid(), Day, setup.Settings.Version, model.Id, 1, 2, false);
        async Task<ScalpRunView> Simulate(Guid id, SimulationRequest options)
        {
            var runId = await service.SimulateAsync(owner, id, options, default);
            Assert.Equal(runId, await service.SimulateAsync(owner, id, options, default));
            db.ChangeTracker.Clear();
            var work = (await service.DiscoverScalpsAsync(true, default)).Single(w => w.PortfolioId == id);
            await service.RunScalpAsync(work, feed, keys, feed, default);
            db.ChangeTracker.Clear();
            return await service.ScalpRunAsync(owner, id, runId, true, default);
        }
        feed.BeforeResponse = async () =>
        {
            await using var read = fixture.Open();
            var observer = new PortfolioService(read, fixture.Clock, config);
            var pending = Assert.Single(await observer.SimulationsAsync(owner, book.Id, default));
            Assert.Equal("running", pending.Status);
            Assert.Equal(15, pending.Minutes);
            var inProgress = await observer.ScalpRunAsync(owner, book.Id, pending.Id, true, default);
            Assert.Equal("setup", Assert.Single(inProgress.Events).Kind);
            Assert.Equal(0, inProgress.Run.Entries);
            feed.BeforeResponse = null;
        };
        var first = await Simulate(book.Id, request);
        Assert.True(first.Run.Status == "completed", first.Run.Error);
        Assert.True(first.ScanCount > 0);
        Assert.Equal(["setup", "review", "entry", "exit"], first.Events.Take(4).Select(e => e.Kind));
        Assert.Equal(1070m, first.Events[0].Target);
        Assert.Equal(1070m, first.Events[2].Target);
        Assert.Equal((50m, 100m), (first.LossLimit, first.ProfitLimit));
        Assert.Equal("approved", first.Events[1].Decision);
        Assert.Equal(feed.Calls, first.Events.Count(e => e.Kind == "setup"));
        Assert.True(first.Run.Entries > 0);
        Assert.Null(first.Run.Gross);
        Assert.Contains(first.Events, e => e.Kind == "entry" && e.Detail.Contains("Option history unavailable"));
        Assert.Equal(0, first.Run.Pending);
        Assert.Equal(data, (await db.Set<ScalpRun>().FindAsync(first.Run.Id))!.AccountId);
        int calls = feed.Calls;
        Assert.True(calls > 0);
        await Assert.ThrowsAsync<PortfolioError>(() => service.SimulateAsync(owner, book.Id, request with
        {
            RequestId = Guid.NewGuid(), SendTelegram = true, Topics = [new(topic.Id, 2, 1)]
        }, default));
        var second = await Simulate(book.Id, request with
        {
            RequestId = Guid.NewGuid(), BudgetUsd = null, SendTelegram = true, Topics = [new(topic.Id, 1, 1)]
        });
        Assert.True(second.Run.Status == "completed", second.Run.Error);
        Assert.Equal(first.Run.Points, second.Run.Points);
        Assert.Equal(calls, feed.Calls);
        Assert.Equal(0, second.Run.SpentUsd);
        Assert.Equal(first.Events.Select(e => e.Detail), second.Events.Select(e => e.Detail));
        Assert.Equal(50000, (await service.ListAsync(owner, default)).Single().Cash);
        Assert.Single(await db.Set<PortfolioCashEntry>().Where(c => c.PortfolioId == book.Id).ToListAsync());
        Assert.False(await db.Set<ScalpRun>().AnyAsync(r => r.PortfolioId == book.Id && !r.Simulation));
        var other = owner with { PrincipalId = Guid.NewGuid() };
        await Assert.ThrowsAsync<PortfolioError>(() => service.SimulationsAsync(other, book.Id, default));
        var sender = new RecordingTopicSender();
        var notifications = new PortfolioNotifications(db, fixture.Clock, keys, sender, NullLogger<PortfolioNotifications>.Instance);
        var ours = await db.Set<PortfolioNotificationPart>().AsNoTracking().Where(p => p.PortfolioId == book.Id).Select(p => p.Id).ToListAsync();
        Assert.True(ours.Count >= 3);
        foreach (var expected in second.Events.Where(e => e.Message != null))
        {
            var id = Assert.Single(await notifications.PendingAsync(default), ours.Contains);
            await notifications.DeliverAsync(id, default);
            await notifications.DeliverAsync(id, default);
            var delivered = sender.Formatted[^1];
            Assert.StartsWith("SIMULATION - NOT A LIVE CALL\n", delivered.Text);
            Assert.EndsWith($"Run: {second.Run.Id:N}", delivered.Text);
            Assert.Equal(TelegramMessageFormatting.Render(expected.Message!).Text, delivered.Text);
            Assert.NotEmpty(delivered.Entities);
        }
        Assert.Equal(ours.Count, sender.Formatted.Count);
        var delivery = Assert.Single((await service.ScalpRunAsync(owner, book.Id, second.Run.Id, true, default)).Deliveries);
        Assert.Equal((7, ours.Count, 0), (delivery.Thread, delivery.Sent, delivery.Pending));
        feed.OptionAccount = data;
        var priced = await Simulate(book.Id, request with { RequestId = Guid.NewGuid(), BudgetUsd = null });
        Assert.Equal(first.Run.Points, priced.Run.Points);
        Assert.Equal(calls, feed.Calls);
        Assert.Equal(0, priced.Run.SpentUsd);
        Assert.Equal(1, priced.Run.Priced);
        Assert.Equal(-650m, priced.Run.Gross);
        Assert.Equal(50000 + priced.Run.Net, priced.Cash);
        var entry = Assert.Single(priced.Events, e => e.Kind == "entry").Premium!;
        var exit = Assert.Single(priced.Events, e => e.Kind == "exit").Premium!;
        Assert.Equal((91m, (decimal?)null, "1m open"), (entry.Entry, entry.Exit, entry.Basis));
        Assert.Equal((entry.Symbol, 81m, "1m close"), (exit.Symbol, exit.Exit, exit.Basis));
        var buy = Assert.Single(priced.Events, e => e.Kind == "entry").Message!;
        var sell = Assert.Single(priced.Events, e => e.Kind == "exit").Message!;
        Assert.Contains("**BUY NIFTY 1000 CE (CALL)**", buy);
        Assert.Contains("Premium (est. 1m open): INR 91.00", buy);
        Assert.Contains("**SELL NIFTY 1000 CE (CALL)**", sell);
        Assert.Contains("Exit premium (est. 1m close): INR 81.00", sell);
        Assert.Contains("Gross: INR -650.00", sell);
        Assert.Contains("Options priced: 1/1", Assert.Single(priced.Events, e => e.Kind == "summary").Message);
        Assert.Equal(50000, (await service.ListAsync(owner, default)).Single().Cash);
        var optionReads = feed.OptionReads;
        var us = await service.CreateAsync(owner, new("QQQ", "us", 0, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, us.Id, new(0, null, 1, model.Id, 1, 2, false, []), default);
        var failedId = await service.SimulateAsync(owner, us.Id, request with { RequestId = Guid.NewGuid() }, default);
        var queued = Assert.Single(await service.SimulationsAsync(owner, us.Id, default));
        Assert.Equal("queued", queued.Status);
        Assert.Empty((await service.ScalpRunAsync(owner, us.Id, failedId, true, default)).Events);
        feed.MissingHistory = true;
        db.ChangeTracker.Clear();
        await service.RunScalpAsync(new(owner, us.Id, true), feed, keys, feed, default);
        feed.MissingHistory = false;
        var failed = Assert.Single(await service.SimulationsAsync(owner, us.Id, default));
        Assert.Equal(("failed", 0, "Minute history unavailable."), (failed.Status, failed.Minutes, failed.Error));
        var failedView = await service.ScalpRunAsync(owner, us.Id, failedId, true, default);
        Assert.Equal(failed.Error, Assert.Single(failedView.Events).Detail);
        Assert.False(failedView.Reconstructed);
        Assert.Equal(calls, feed.Calls);
        var qqq = await Simulate(us.Id, request with { RequestId = Guid.NewGuid() });
        Assert.True(qqq.Run.Status == "completed", qqq.Run.Error);
        Assert.Equal((1.50m, 4.50m), (qqq.LossLimit, qqq.ProfitLimit));
        Assert.Contains(qqq.Events, e => e.Kind == "entry" && e.Message!.Contains("Pullback: EMA21"));
        Assert.Null(qqq.Cash);
        Assert.Equal(optionReads, feed.OptionReads);
        Assert.False(await db.Set<PortfolioCashEntry>().AnyAsync(c => c.PortfolioId == us.Id));
        feed.Flat = true;
        for (int i = 0; i < 8; ++i)
            await Simulate(book.Id, request with { RequestId = Guid.NewGuid(), Date = Day.AddDays(-1) });
        var history = await service.SimulationsAsync(owner, book.Id, default);
        Assert.Equal(10, history.Length);
        var quiet = await service.ScalpRunAsync(owner, book.Id, history[0].Id, true, default);
        Assert.Equal(241, quiet.ScanCount);
        Assert.DoesNotContain(quiet.Events, e => e.Kind is "setup" or "review" or "entry");
        Assert.Equal(second.Run.Id, history[^1].Id);
        Assert.DoesNotContain(history, r => r.Id == first.Run.Id);
        Assert.Equal(first.Run.Id, await service.SimulateAsync(owner, book.Id, request, default));
        Assert.Equal(new[] { qqq.Run.Id, failedId }, (await service.SimulationsAsync(owner, us.Id, default)).Select(r => r.Id));
        Assert.DoesNotContain(await notifications.PendingAsync(default), ours.Contains);
    }
}
