using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramOutboxSqlTests
{
    [PortfolioSqlFact]
    public async Task RichPaperReceiptSplitsAtomicallyAndReplayDoesNotRepeatParts()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var day = new DateOnly(2030, 2, 4);
        var open = new DateTimeOffset(day.ToDateTime(new TimeOnly(3, 45)), TimeSpan.Zero);
        fixture.Clock.Now = open.AddMinutes(30);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var book = await service.CreateAsync(owner, new("Multipart fixture", "india", 20000m, null, "fixture"), default);
        await service.SetGrantAsync(owner, book.Id, executor.PrincipalId, new(false, true), default);
        await EnableTestTopicAsync(db, owner, book.Id);
        db.Add(new PortfolioExchangeSession("india", day, open, open.AddHours(6),
            "fixture", open.AddDays(-1)));
        var prior = day.AddDays(-3);
        db.Add(new PortfolioExchangeSession("india", prior, open.AddDays(-3), open.AddDays(-3).AddHours(6),
            "fixture", open.AddDays(-4)));
        var planId = Guid.NewGuid();
        db.Add(new PortfolioPlan { Id = planId, PortfolioId = book.Id, TargetSession = day, AsOfSession = prior,
            SnapshotId = "fixture", SourceDigest = "fixture", ProfileVersion = 1, At = open.AddDays(-1), Active = false });
        var observations = new List<PortfolioObservedPrice>();
        for (var i = 0; i < 80; i++)
        {
            var ticker = $"HOLD{i:D3}";
            var itemId = Guid.NewGuid();
            db.Add(new PortfolioWatchItem { Id = itemId, PortfolioId = book.Id, PlanId = planId, Ticker = ticker,
                Rank = i + 1, Reason = "fixture", FirstSession = prior, LastSession = day.AddDays(10), Status = "converted",
                SetupKey = ticker, Trigger = 100, MaxEntry = 102, Stop = 95, MaxQuantity = 1 });
            db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = book.Id, WatchItemId = itemId, Ticker = ticker,
                Quantity = 1, Entry = 100, InitialStop = 95, CurrentStop = 95, EntryCost = 100.1m,
                LastPrice = 100, MarkAt = open.AddDays(-1), OpenedAt = open.AddDays(-1) });
            db.Add(new PortfolioCashEntry(Guid.NewGuid(), book.Id, Guid.NewGuid(), "entry", -100.1m,
                open.AddDays(-1), ticker));
            observations.Add(new(ticker, 100, fixture.Clock.Now, "zerodha"));
        }
        await db.SaveChangesAsync();
        var current = await db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == book.Id);
        var request = new PortfolioTickRequest(Guid.NewGuid(), current.Revision, "morning", observations, null);
        var result = Assert.IsType<SwingRunResult>(await service.ExecuteTickAsync(executor, book.Id, request, false,
            new SwingPortfolioContextService(db), default));
        Assert.Equal("processed", result.Status);
        var messages = await db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == book.Id && d.Kind == "swing")
            .OrderBy(d => d.AvailableAt).ToArrayAsync();
        Assert.True(messages.Length > 1);
        Assert.Equal(request.RequestId, messages[0].ReceiptId);
        Assert.Equal(messages.Length, messages.Select(d => d.ReceiptId).Distinct().Count());
        Assert.All(messages, d =>
        {
            Assert.InRange(d.Message.Length, 1, 1600);
            Assert.Equal("pending", d.Status);
            Assert.Contains(request.RequestId.ToString("D"), d.Message);
        });
        var combined = string.Join("\n", messages.Select(d => TelegramMessageFormatting.Render(d.Message).Text));
        Assert.Contains("Current positions after run (80)", combined);
        Assert.Contains("HOLD000\nlong 1", combined);
        Assert.Contains("HOLD079\nlong 1", combined);
        Assert.Contains("Total defined open risk: INR 415.60", combined);
        Assert.Contains("Equity at last recorded marks: INR 19992.00", combined);
        var replay = Assert.IsType<SwingRunResult>(await service.ExecuteTickAsync(executor, book.Id, request, false,
            new SwingPortfolioContextService(db), default));
        Assert.Equal("already_processed", replay.Status);
        Assert.Equal(messages.Length, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == book.Id && d.Kind == "swing"));
        var native = executor with { NativeScheduleVersion = 1 };
        var config = NativePaperDeliveryTests.Configuration(owner, native, book.Id, "india");
        var cipher = new TelegramTokenCipher(config);
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.OwnerId == owner.PrincipalId);
        bot.Ciphertext = cipher.Protect(bot, $"{bot.BotUserId}:{new string('F', 35)}");
        await db.SaveChangesAsync();
        var telegram = new TelegramSettingsService(db, fixture.Clock, cipher);
        var sender = new NativePaperDeliveryTests.Sender();
        Assert.True((await telegram.DeliverNativePaperAsync(native, book.Id, replay, config, service, sender, default)).Sent);
        Assert.True((await telegram.DeliverNativePaperAsync(native, book.Id, replay, config, service, sender, default)).Sent);
        Assert.Equal(messages.Select(d => TelegramMessageFormatting.Render(d.Message).Text), sender.Messages.Select(m => m.Text));
        Assert.Equal(messages.Length, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == book.Id && d.Status == "sent"));
    }
}
