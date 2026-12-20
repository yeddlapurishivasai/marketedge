using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class ScalpSqlTests
{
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
            if (india)
            {
                Assert.Equal(60m, snapshot.GetProperty("minimum_target_points").GetDecimal());
                Assert.Contains("NSE-R2", body.GetProperty("instructions").GetString());
            }
            else Assert.False(snapshot.TryGetProperty("minimum_target_points", out _));
            var answer = new
            {
                policy = india ? "NSE-R2" : "QQQ-R1", decision = "APPROVE", side = snapshot.GetProperty("eligible").GetString(),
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
            if (clock == null) Assert.Null(accountId);
            else Assert.NotNull(accountId);
            var hours = FeedHours.For(market, date);
            decimal P(int n) => market == "india" ? n : 500m + (n - 1000) * .02m;
            var bars = Enumerable.Range(0, (int)(hours.Close - hours.Open).TotalMinutes).Select(i =>
            {
                var at = hours.Open.AddMinutes(i);
                MinuteBar Bar(int o, int h, int l, int c) => new(at, P(o), P(h), P(l), P(c));
                if (Flat || i < 5) return Bar(1000, 1001, 999, 1000);
                if (i < 10) return Bar(1000, 1011, 999, 1010);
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
            clock.Now = at;
            yield return new(1020, at, at, []);
            await reviewed.Task.WaitAsync(ct);
            await Task.Delay(100, ct);
            var contract = new OptionContract("sahi", "NIFTY_TEST", "42", session, 1000, "CE", 65, .05m);
            var entry = clock.Now = at.AddSeconds(1);
            yield return new(1020, entry, entry, [new(contract, 90, 65, 91, 65, entry, entry)]);
            var exit = clock.Now = at.AddSeconds(2);
            yield return new(995, exit, exit, [new(contract, 81, 65, 82, 65, exit, exit)]);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [PortfolioSqlFact]
    public async Task DailyRunnerFencesACompetingWorkerAndBooksBothIndiaCashLegs()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        fixture.Clock.Now = FeedHours.For("india", Day).Open.AddMinutes(15).AddSeconds(-1);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock, config);
        var accounts = new BrokerSessions(db, keys, fixture.Clock);
        var account = await accounts.ConfigureAsync(owner, null, new("zerodha", "Daily", "test", "fixture", false), default);
        await accounts.ConnectAsync(await accounts.GetAsync(owner, account.Id, default),
            new("Daily", "fixture", fixture.Clock.Now.AddDays(1)), default);
        var model = new PortfolioModel
        {
            Id = Guid.NewGuid(), Name = "Astra", Deployment = "gpt-6.3-astra", TenantId = owner.TenantId,
            Endpoint = "https://fixture.openai.azure.com/openai/v1/responses", Version = 1, Enabled = true,
            InputRate = 8, OutputRate = 40, ContextTokens = 64000, OutputTokens = 4096
        };
        model.ProtectedKey = PortfolioProtection.Model(keys, model).Protect("fixture");
        db.Add(model);
        await db.SaveChangesAsync();
        var book = await service.CreateAsync(owner, new("Daily", "india", 50000, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, book.Id, new(0, account.Id, 1, model.Id, 1, 2, true, []), default);
        var work = Assert.Single(await service.DiscoverScalpsAsync(false, default), w => w.PortfolioId == book.Id);
        db.ChangeTracker.Clear();
        var feed = new Fixtures(fixture.Clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var daily = service.RunScalpAsync(work, feed, keys, feed, timeout.Token);
        await using var observer = fixture.Open();
        var rival = new PortfolioService(observer, fixture.Clock, config);
        try
        {
            while (!daily.IsCompleted && !await observer.Set<ScalpRun>().AnyAsync(r =>
                r.PortfolioId == book.Id && r.Points != 0, timeout.Token))
                await Task.Delay(40, timeout.Token);
            await rival.RunScalpAsync(work, feed, keys, feed, timeout.Token);
            var dashboard = await rival.ScalpingAsync(owner, book.Id, timeout.Token);
            var run = Assert.IsType<ScalpRunView>(dashboard.Today);
            Assert.Equal(-25, run.Run.Points);
            Assert.Equal(1080m, Assert.Single(run.Events, e => e.Kind == "entry").Target);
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
        Assert.True(finished.Run.Status == "completed", finished.Run.Error);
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
        Assert.Equal(3, await observer.Set<PortfolioCashEntry>().CountAsync(x => x.PortfolioId == book.Id));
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
        Assert.Equal(1080m, first.Events[0].Target);
        Assert.Equal(1080m, first.Events[2].Target);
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
        var sender = new NativePaperDeliveryTests.Sender();
        var notifications = new PortfolioNotifications(db, fixture.Clock, keys, sender, NullLogger<PortfolioNotifications>.Instance);
        var ours = await db.Set<PortfolioNotificationPart>().AsNoTracking().Where(p => p.PortfolioId == book.Id).Select(p => p.Id).ToListAsync();
        Assert.True(ours.Count >= 3);
        foreach (var expected in second.Events.Where(e => e.Message != null))
        {
            var id = Assert.Single(await notifications.PendingAsync(default), ours.Contains);
            await notifications.DeliverAsync(id, default);
            await notifications.DeliverAsync(id, default);
            Assert.Contains("SIMULATION - NOT A LIVE CALL", sender.Messages[^1].Text);
            Assert.Contains(expected.Message!.Split('\n')[2], sender.Messages[^1].Text);
        }
        Assert.Equal(ours.Count, sender.Messages.Count);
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
        Assert.Equal(50000, (await service.ListAsync(owner, default)).Single().Cash);
        var optionReads = feed.OptionReads;
        var us = await service.CreateAsync(owner, new("QQQ", "us", 0, "", null, ScalpSession.Strategy), default);
        await service.ConfigureScalpingAsync(owner, us.Id, new(0, null, 1, model.Id, 1, 2, false, []), default);
        var qqq = await Simulate(us.Id, request with { RequestId = Guid.NewGuid() });
        Assert.True(qqq.Run.Status == "completed", qqq.Run.Error);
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
        Assert.Single(await service.SimulationsAsync(owner, us.Id, default));
        Assert.DoesNotContain(await notifications.PendingAsync(default), ours.Contains);
    }
}
