using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class ManualChatRunTests
{
    private static JsonElement Json(object value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class FixtureQuotes : IManualYahooCandle, IKiteSwingCandleClient
    {
        public int Reads { get; private set; }
        public decimal? Price { get; set; } = 101m;
        public Func<Task>? BeforeRead { get; set; }
        public async Task<decimal?> ReadAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct)
        {
            Assert.Equal(("india", "PAPERBUY"), (market, ticker));
            Reads++;
            if (BeforeRead != null) await BeforeRead();
            return Price;
        }
        public Task<decimal?> ReadCloseAsync(string key, string token, string symbol, DateTimeOffset end, CancellationToken ct) =>
            throw new InvalidOperationException("The fixture has no broker connection.");
    }

    [PortfolioSqlFact]
    public async Task OwnerCommandsPublishIntoOpenBookAndEvaluateOncePerSubsequentCompletedCandle()
    {
        var f = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await f.SeedAsync();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var chat = owner with { PrincipalId = Guid.NewGuid() };
        var day = SwingPortfolioPaperFlowFixture.Target;
        await using var db = f.Open();
        var book = await new PortfolioService(db, f.Clock).CreateAsync(owner,
            new("Manual test", "india", 1000m, "Fixture", "fixture"), default);
        var id = book.Id;
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, owner, id);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Portfolios:AllowYahooFills"]="true", ["Portfolios:AzureSwing:TenantId"]=owner.TenantId.ToString(),
            ["Portfolios:AzureSwing:OwnerId"]=owner.PrincipalId.ToString(), ["Portfolios:AzureSwing:india"]=id.ToString(),
            ["Portfolios:AzureSwing:ChatPlanner"]=chat.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:Planner"]=Guid.NewGuid().ToString(), ["Portfolios:AzureSwing:Executor"]=Guid.NewGuid().ToString()
        }).Build();
        var service = new PortfolioService(db, f.Clock, cfg);
        var evidence = new SwingPortfolioContextService(db);
        var quotes = new FixtureQuotes();
        var candles = new BrokerCandles(new BrokerSessions(db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), f.Clock), quotes, null!);
        Task<object> Paper(PortfolioActor who) => service.RunManualPaperAsync(who, id, candles, quotes, evidence, default);
        async Task<PortfolioActor> Due(string lane) => chat with { ScheduleJobId = Assert.IsType<SwingClaim>(
            (await service.ClaimSwingJobAsync(chat, id, lane, new("india"), default, embedded: true)).Job).JobId };
        async Task Finish(PortfolioActor who, string lane) =>
            await service.FinishSwingJobAsync(chat, id, lane, new(who.ScheduleJobId!.Value, "succeeded", null), default, embedded: true);

        var schedule = await service.SetSwingScheduleAsync(owner, id, new(true, 60, 0), default);
        var prior = SwingPortfolioPaperFlowFixture.AsOf;
        f.Clock.Now = PortfolioService.FixedWatchlistTime("india", prior).AddSeconds(1);
        var nightly = await Due("plan");
        Assert.Equal(day, (await service.ReconcilePlanningWatchlistAsync(nightly, id, default, prior)).TargetSession);
        Assert.Equal(day, Json(await service.PlanningScreenAsync(nightly, id, evidence, default, prior))
            .GetProperty("targetSession").Deserialize<DateOnly>());
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(()=>service.PreviewScreenAsync(nightly,id,evidence,default))).Status);
        await Finish(nightly, "plan");
        f.Clock.Now = SwingPortfolioPaperFlowFixture.Morning.AddMinutes(1);
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => Paper(owner))).Status);
        Assert.Equal(0, quotes.Reads);
        var screen = Json(await service.PlanningScreenAsync(chat, id, evidence, default));
        Assert.Equal(day, screen.GetProperty("targetSession").Deserialize<DateOnly>());
        var snapshot = screen.GetProperty("snapshotId").GetString()!;
        await service.ReserveWatchlistBudgetAsync(chat, id, new(snapshot, day), evidence, default);
        string[] names = ["PAPERBUY"];
        var deep = Json(await service.PlanningFinalistsAsync(chat, id, new(snapshot, names), evidence, default));
        Assert.Equal(SwingPortfolioPaperFlowFixture.AsOf, deep.GetProperty("asOfSession").Deserialize<DateOnly>());
        var stop = Assert.Single(deep.GetProperty("candidates")[0].GetProperty("confirmedSwingLows").EnumerateObject()).Name;
        var pick = new PortfolioPick("PAPERBUY",80,"Fixture selection",100,102,stop,10,
            new("Setup","Confirmation","Invalidation","Priority"));
        var plan = await service.SubmitFinalistsAsync(chat,id,new(snapshot,names,new(snapshot,id,day,[pick])),evidence,default);
        Assert.True(plan.Created);
        Assert.Equal(day, plan.TargetSession);
        // The initial publication already used this session's reservation. Separate explicit
        // invocations can still screen and save against it without issuing any test ticket.
        var snapshots=new HashSet<string>();
        var telegramReceipt = Guid.NewGuid();
        db.Add(new PortfolioActivity(telegramReceipt, id, chat.PrincipalId, "telegram_command", "fixture:watchlist", f.Clock.Now));
        await db.SaveChangesAsync();
        foreach (var _ in Enumerable.Range(0,2))
        {
            var run=chat with {WatchlistRunId=Guid.NewGuid()};
            var current=Json(await service.PreviewScreenAsync(run,id,evidence,default));
            var key=current.GetProperty("snapshotId").GetString()!;
            Assert.True(snapshots.Add(key));
            await service.ReservePreviewBudgetAsync(run,id,new(key,day),evidence,default);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>service.ReservePreviewBudgetAsync(run,id,new(key,day),evidence,default))).Status);
            var saved=await service.SaveWatchlistPreviewAsync(run,id,new(key,[],new(key,id,day,[])),evidence,default);
            Assert.Equal(plan.PlanId,saved.PlanId);
        }
        var reused = chat with { WatchlistRunId = telegramReceipt };
        var reusedScreen = Json(await service.PreviewScreenAsync(reused, id, evidence, default));
        var reusedSnapshot = reusedScreen.GetProperty("snapshotId").GetString()!;
        var reusedError = await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReservePreviewBudgetAsync(reused, id, new(reusedSnapshot, day), evidence, default));
        Assert.Contains("already admitted", reusedError.Message);
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(x => x.PortfolioId == id));
        var morning = (await Due("execute")) with { NativeScheduleVersion = schedule.Version };
        var strictConfig = new ConfigurationBuilder().AddConfiguration(cfg)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Portfolios:AllowYahooFills"] = "false" }).Build();
        var strictService = new PortfolioService(db, f.Clock, strictConfig);
        var beforeFallback = quotes.Reads;
        var brokerError = await Assert.ThrowsAsync<PortfolioError>(() => strictService.RunManualPaperAsync(morning, id,
            candles, quotes, evidence, default));
        Assert.Equal("relogin-required", brokerError.Message);
        Assert.Equal(beforeFallback, quotes.Reads);
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == id));
        quotes.Price = null;
        var noCandle = await Assert.ThrowsAsync<PortfolioError>(() => Paper(morning));
        Assert.Contains("No permitted fresh completed candles", noCandle.Message);
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == id));
        quotes.Price = 101m;
        var first = Json(await Paper(morning));
        Assert.Equal("morning", first.GetProperty("slot").GetString());
        Assert.Equal("already_processed", Json(await Paper(chat)).GetProperty("status").GetString());
        await Finish(morning, "execute");
        Assert.Contains(first.GetProperty("actions").EnumerateArray(), a => a.GetProperty("reason").GetString()=="awaiting_first_full_candle");
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(x => x.PortfolioId == id));
        f.Clock.Now = f.Clock.Now.AddMinutes(10);
        var traded = Json(await Paper(chat));
        Assert.Contains(traded.GetProperty("actions").EnumerateArray(), a => a.GetProperty("kind").GetString()=="entry");
        var entryNotice = await db.Set<TelegramDelivery>().AsNoTracking()
            .SingleAsync(d => d.PortfolioId == id && d.Kind == "swing" && d.ReceiptId == traded.GetProperty("runId").GetGuid());
        Assert.Contains("**Current positions after run (1)**", entryNotice.Message);
        Assert.Contains("**PAPERBUY**\nlong 3\nEntry: 101.00\nMark: 101.00\nSL: 95.00", entryNotice.Message);
        Assert.Contains("Total defined open risk: INR 18.588", entryNotice.Message);
        var noticeCount = await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == id && d.Kind == "swing");
        var reads = quotes.Reads;
        foreach (var _ in Enumerable.Range(0, 20))
        {
            var replay = Json(await Paper(chat));
            Assert.Equal("already_processed", replay.GetProperty("status").GetString());
            Assert.Equal(traded.GetProperty("runId").GetGuid(), replay.GetProperty("runId").GetGuid());
        }
        Assert.Equal(reads, quotes.Reads);
        Assert.Equal(noticeCount, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == id && d.Kind == "swing"));
        Assert.Single(await db.Set<PortfolioFill>().Where(x => x.PortfolioId == id).ToListAsync());
        f.Clock.Now = f.Clock.Now.AddMinutes(5);
        var native = chat with { NativeScheduleVersion = schedule.Version };
        var disabledVersion = 0;
        var ticksBefore = await db.Set<PortfolioTick>().CountAsync(t => t.PortfolioId == id);
        quotes.BeforeRead = async () =>
            disabledVersion = (await service.SetSwingScheduleAsync(owner, id, new(false, 60, schedule.Version), default)).Version;
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Paper(native))).Status);
        Assert.True(disabledVersion > 0);
        Assert.Equal(ticksBefore, await db.Set<PortfolioTick>().CountAsync(t => t.PortfolioId == id));
        Assert.Equal(noticeCount, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == id && d.Kind == "swing"));
        quotes.BeforeRead = null;
        schedule = await service.SetSwingScheduleAsync(owner, id, new(true, 60, disabledVersion), default);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Paper(native))).Status);
        f.Clock.Now = new DateTimeOffset(day.ToDateTime(new TimeOnly(9,31)), TimeSpan.Zero);
        var afternoon = (await Due("execute")) with { NativeScheduleVersion = schedule.Version };
        Assert.Equal("afternoon", Json(await Paper(afternoon)).GetProperty("slot").GetString());
        await service.SetSwingScheduleAsync(owner, id, new(false,60,schedule.Version), default);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(()=>Paper(afternoon))).Status);
        f.Clock.Now = f.Clock.Now.AddMinutes(5);
        var unscheduled = Json(await Paper(chat));
        Assert.Equal("processed", unscheduled.GetProperty("status").GetString());
        Assert.Equal("intraday", unscheduled.GetProperty("slot").GetString());
        f.Clock.Now = f.Clock.Now.AddMinutes(5);
        quotes.Price = 120m;
        var protectedRun = Json(await Paper(chat));
        Assert.Contains(protectedRun.GetProperty("actions").EnumerateArray(), a => a.GetProperty("kind").GetString() == "stop_move");
        var protectedNotice = await db.Set<TelegramDelivery>().AsNoTracking().SingleAsync(d =>
            d.PortfolioId == id && d.Kind == "swing" && d.ReceiptId == protectedRun.GetProperty("runId").GetGuid());
        Assert.Contains("**PAPERBUY**\nSL 95.00 -> 101.00", protectedNotice.Message);
        Assert.Contains("Mark: 120.00\nSL: 101.00", protectedNotice.Message);
        Assert.Contains("Total defined open risk: INR 0.606", protectedNotice.Message);
        f.Clock.Now = f.Clock.Now.AddMinutes(5);
        quotes.Price = 99m;
        var exitedRun = Json(await Paper(chat));
        Assert.Contains(exitedRun.GetProperty("actions").EnumerateArray(), a => a.GetProperty("kind").GetString() == "exit");
        var exitedNotice = await db.Set<TelegramDelivery>().AsNoTracking().SingleAsync(d =>
            d.PortfolioId == id && d.Kind == "swing" && d.ReceiptId == exitedRun.GetProperty("runId").GetGuid());
        Assert.Contains("**Exits (1)**\n\n**PAPERBUY**\nQuantity: 3\nPrice: 99.00\nPrevious SL: 101.00", exitedNotice.Message);
        Assert.Contains("**Current positions after run (0)**\nNone.", exitedNotice.Message);
        Assert.Contains("Total defined open risk: INR 0.00", exitedNotice.Message);
        f.Clock.Now = new DateTimeOffset(day.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
        quotes.Price = 120m;
        var finalCandle = Json(await Paper(chat));
        Assert.Equal("processed", finalCandle.GetProperty("status").GetString());
        Assert.Equal(f.Clock.Now, finalCandle.GetProperty("windowStart").GetDateTimeOffset());
        var finalRunId = finalCandle.GetProperty("runId").GetGuid();
        var digest = await db.Set<TelegramDelivery>().AsNoTracking()
            .SingleAsync(d => d.PortfolioId == id && d.Kind == "swing" && d.ReceiptId == finalRunId);
        Assert.Contains("**Paper Swing daily digest**", digest.Message);
        f.Clock.Now = f.Clock.Now.AddMinutes(4);
        var finalReplay = Json(await Paper(chat));
        Assert.Equal("already_processed", finalReplay.GetProperty("status").GetString());
        Assert.Equal(finalRunId, finalReplay.GetProperty("runId").GetGuid());
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        Assert.Equal("market_closed", Json(await Paper(chat)).GetProperty("status").GetString());
    }

    [Fact]
    public void YahooAdapterAcceptsOnlyTheExactUnadjustedFiveMinuteClose()
    {
        static JsonElement Chart(long[] stamps, decimal[] closes, string symbol="SYNTH") => Json(new {
            chart = new { error = (string?)null, result = new[] { new {
                meta = new { symbol, dataGranularity="5m" }, timestamp=stamps,
                indicators=new { quote=new[] { new { open=closes, high=closes, low=closes, close=closes } } }
            } } }
        });
        Assert.Equal(12m, ManualYahooCandle.ReadChart(Chart([300,600],[12,999]),"SYNTH",300));
        Assert.Null(ManualYahooCandle.ReadChart(Chart([600],[999]),"SYNTH",300));
        Assert.Throws<PortfolioError>(()=>ManualYahooCandle.ReadChart(Chart([300,300],[12,13]),"SYNTH",300));
        Assert.Throws<PortfolioError>(()=>ManualYahooCandle.ReadChart(Chart([300],[12]),"OTHER",300));
    }
}
