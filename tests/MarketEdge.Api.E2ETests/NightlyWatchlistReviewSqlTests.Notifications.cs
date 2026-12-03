using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed partial class NightlyWatchlistReviewSqlTests
{
    [PortfolioSqlFact]
    public async Task TenShortlistedOneReviewedZeroSelectedRemainAuthoritativeInStoredReceiptAndFormattedMessage()
    {
        var s = await Scenario.CreateAsync();
        await using var db = s.Fixture.Open();
        var names = await AddNotificationCandidatesAsync(s, db);
        var service = s.Service(db);
        var source = new SwingPortfolioContextService(db);
        var screen = Json(await service.NightlyReviewScreenAsync(s.Run, s.Id, source, default));
        var screened = screen.GetProperty("eligibleCount").GetInt32();
        var snapshot = await s.ReserveAsync(service, source);
        var baseline = s.Request(snapshot);
        var request = baseline with
        {
            ShortlistedTickers = names,
            Selection = baseline.Selection with
            {
                Watchlist = [],
                Priority = baseline.Selection.Priority.Where(t => t != s.NewTicker).ToArray()
            }
        };
        var invalid = new[]
        {
            request with { ShortlistedTickers = [names[0], names[0]] },
            request with { ShortlistedTickers = ["UNKNOWN"] },
            request with { Tickers = [names[1]] },
            request with { Tickers = [names[0], names[2]] },
            request with { ShortlistedTickers = names.Skip(1).ToArray() }
        };
        foreach (var value in invalid)
        {
            await ErrorAsync(400, () => service.SubmitNightlyReviewAsync(s.Run, s.Id, value, source, default));
            Assert.False(await db.Set<WatchlistReviewRun>().AnyAsync(r => r.PortfolioId == s.Id));
            await AssertNoTradesAsync(db, s.Id);
        }
        var result = await service.SubmitNightlyReviewAsync(s.Run, s.Id, request, source, default);
        Assert.NotNull(result.RunSummary);
        Assert.Equal(screened, result.RunSummary.ScreenedCount);
        Assert.Equal(names, result.RunSummary.ShortlistedTickers);
        Assert.Empty(result.RunSummary.SelectedTickers);
        Assert.Equal([s.NewTicker], result.ReviewedTickers);
        Assert.Empty(result.Added);
        var saved = await db.Set<WatchlistReviewRun>().AsNoTracking().SingleAsync(r => r.PortfolioId == s.Id);
        var persisted = JsonSerializer.Deserialize<WatchlistReviewResult>(saved.ResultJson, WebJson)!;
        Assert.Equal(Json(result).GetRawText(), Json(persisted).GetRawText());
        var replay = await service.SubmitNightlyReviewAsync(s.Run, s.Id, request, source, default);
        Assert.Equal(Json(result).GetRawText(), Json(replay).GetRawText());

        var config = NativePaperDeliveryTests.Configuration(s.Owner, s.Run, s.Id, "india");
        var cipher = new TelegramTokenCipher(config);
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, s.Owner, s.Id);
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.OwnerId == s.Owner.PrincipalId);
        bot.Ciphertext = cipher.Protect(bot, $"{bot.BotUserId}:{new string('F', 35)}");
        await db.SaveChangesAsync();
        var sender = new NativePaperDeliveryTests.Sender();
        var notifications = new TelegramSettingsService(db, s.Fixture.Clock, cipher);
        await notifications.SendWatchlistAsync(s.Run, s.Id,
            new(s.Run.WatchlistRunId!.Value, PlanId: result.PlanId, RunStatus: "reviewed",
                RunSummary: new(9999, ["FORGED"], ["FORGED"])), config, sender, default);
        var text = string.Join("\n", sender.Messages.Select(m => m.Text));
        Assert.Contains($"Looked at: {screened}\nShortlisted: 10\nSelected: 0", text);
        Assert.Contains("Chart-reviewed new finalists (1)", text);
        Assert.Contains("AI-shortlisted finalists", text);
        Assert.All(names, ticker => Assert.Contains(ticker, text));
        Assert.DoesNotContain("Counts unavailable for this run", text);
        Assert.DoesNotContain("FORGED", text);
        Assert.Contains(sender.Formatted, message => message.Entities.Count > 0);
        Assert.All(sender.Formatted, message => Assert.DoesNotContain("**", message.Text));
        await AssertNoTradesAsync(db, s.Id);
    }

    [Fact]
    public void MissingMetadataKeepsLegacySubmissionHashShapeAndDoesNotInventCounts()
    {
        var request = new SubmitWatchlistReview("snapshot", [],
            new("snapshot", Guid.NewGuid(), new(2030, 1, 2), [], [], []));
        var json = Json(request);
        Assert.Equal(3, json.EnumerateObject().Count());
        Assert.False(json.TryGetProperty("shortlistedTickers", out _));
        var result = new WatchlistReviewResult("reviewed", Guid.NewGuid(), Guid.NewGuid(),
            new(2030, 1, 2), 1, 0, [], [], [], [], [], [], []);
        var legacy = JsonSerializer.Deserialize<WatchlistReviewResult>(Json(result).GetRawText(), WebJson)!;
        Assert.Null(legacy.RunSummary);
        Assert.Null(legacy.ReviewedTickers);
        Assert.False(Json(result).TryGetProperty("runSummary", out _));
    }

    private static async Task<string[]> AddNotificationCandidatesAsync(Scenario s, MarketEdgeDbContext db)
    {
        var names = new[] { s.NewTicker }.Concat(Enumerable.Range(0, 9)
            .Select(_ => "NM" + Guid.NewGuid().ToString("N")[..18].ToUpperInvariant())).ToArray();
        db.AddRange(names.Skip(1).Select(t => new IndianTicker { Ticker = t, Exchange = "NSE", Active = true }));
        await db.SaveChangesAsync();
        var bars = await db.IndianBars1D.AsNoTracking().Where(b => b.Ticker == s.NewTicker && b.BarDate <= AsOf).ToArrayAsync();
        var stage = await db.IndianStageAnalysisResults.AsNoTracking().SingleAsync(r => r.Symbol == s.NewTicker);
        var scanner = await db.IndianTechnicalScannerResults.AsNoTracking().SingleAsync(r => r.Symbol == s.NewTicker);
        foreach (var ticker in names.Skip(1))
        {
            db.AddRange(bars.Select(b => new IndianBar1D
            {
                Ticker = ticker, BarDate = b.BarDate, Open = b.Open, High = b.High, Low = b.Low,
                Close = b.Close, Volume = b.Volume
            }));
            db.Add(new IndianStageAnalysisResult
            {
                RunId = stage.RunId, WeekNumber = stage.WeekNumber, Symbol = ticker, CompanyName = ticker,
                SectorId = stage.SectorId, SectorName = stage.SectorName, IsStage2 = true,
                Classification = stage.Classification, Quadrant = stage.Quadrant, CreatedAt = stage.CreatedAt
            });
            db.Add(new IndianTechnicalScannerResult
            {
                RunId = scanner.RunId, ScannerName = scanner.ScannerName, ScanDate = scanner.ScanDate,
                Symbol = ticker, CreatedAt = scanner.CreatedAt
            });
        }
        await db.SaveChangesAsync();
        return names;
    }
}
