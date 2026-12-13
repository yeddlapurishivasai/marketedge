using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class TelegramPortfolioMessageTests
{
    private static readonly DateTimeOffset Candle = DateTimeOffset.Parse("2026-11-30T15:00:00Z");
    private static PaperPortfolio Book(string market = "us") => new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), OwnerId = Guid.NewGuid(),
        Name = "PAPER fixture", Market = market, Currency = market == "india" ? "INR" : "USD"
    };

    private static PortfolioPosition Position(string ticker, int quantity, decimal entry, decimal stop,
        decimal cost, decimal? mark) => new()
    {
        Id = Guid.NewGuid(), PortfolioId = Guid.NewGuid(), WatchItemId = Guid.NewGuid(), Ticker = ticker,
        Quantity = quantity, Entry = entry, InitialStop = stop, CurrentStop = stop,
        EntryCost = cost, LastPrice = mark, MarkAt = mark.HasValue ? Candle : null, OpenedAt = Candle.AddDays(-1)
    };

    [Fact]
    public void PaperReceiptShowsChangesPostRunPositionsAndNonOffsettingRisk()
    {
        var entered = Position("ENTRY", 3, 101, 95, 303.303m, 101);
        var held = Position("HOLD", 2, 100, 102, 200.2m, 110);
        var exited = Position("EXIT", 5, 100, 97, 500.5m, 99);
        exited.Status = "closed";
        exited.ClosedAt = Candle;
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 11, 30), Candle, "morning", 2,
        [
            new("entry", "within_entry_band", "ENTRY", entered.Id, 3, 101, Stop: 95,
                AllocationCapPct: 20, AllocationPct: 18.5m, PlannedRiskPct: 1.75m),
            new("exit", "stop_exit", "EXIT", exited.Id, 5, 99, RealizedPnl: -6),
            new("stop_move", "protect_profit", "HOLD", held.Id, Price: 110, PreviousStop: 98, Stop: 102),
            new("skip", "outside_entry_band", "WAITING")
        ]);
        var text = TelegramMessageFormatting.Render(TelegramPortfolioMessages.PaperRun(Book(), run, [entered, held, exited], 1000m)).Text;
        Assert.Contains("Completed candle ending: 2026-11-30 10:00 -05:00", text);
        Assert.Contains("Entries (1)\n\nENTRY\nQuantity: 3\nPrice: 101.00\nInitial SL: 95.00\nPosition allocation: 18.50% of equity (cap 20.00%)\nPlanned loss at initial SL: 1.75% of equity\nReason: entry band met", text);
        Assert.Contains("EXIT\nQuantity: 5\nPrice: 99.00\nPrevious SL: 97.00\nRealized P&L: -6.00 (USD)\nReason: SL hit", text);
        Assert.Contains("HOLD\nSL 98.00 -> 102.00\nMark: 110.00\nReason: profit protection", text);
        Assert.Contains("Current positions after run (2)", text);
        var after = text[(text.IndexOf("Current positions after run", StringComparison.Ordinal))..];
        Assert.DoesNotContain("EXIT\n", after);
        Assert.Contains("HOLD\nlong 2\nEntry: 100.00\nMark: 110.00\nSL: 102.00", after);
        Assert.Contains("Total defined open risk: USD 18.588", text);
        Assert.Contains("Equity at last recorded marks: USD 1523.00", text);
        Assert.Contains("Realized P&L this run: -6.00", text);
        Assert.Contains("WAITING\noutside planned entry band", text);
    }

    [Fact]
    public void DailyDigestSummarizesNoActionCandleChecks()
    {
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 11, 30), Candle,
            "intraday", 2, [new("skip", "hold", "HOLD")]);

        var text = TelegramPortfolioMessages.PaperDailyDigest(Book(), run, 72);

        Assert.Contains("Session: 2026-11-30", text);
        Assert.Contains("Completed candle evaluations: 72", text);
        Assert.Contains("No trade or stop action was required in the final evaluation.", text);
    }

    [Fact]
    public void MissingMarksAndUnboundedPositionsAreNeverReportedAsZeroRiskOrKnownEquity()
    {
        var missing = Position("MISSING", 1, 100, 95, 100.1m, null);
        var shortPosition = Position("SHORT", 1, 10, 0, 500, 10);
        shortPosition.Origin = "agent";
        shortPosition.Direction = "short";
        shortPosition.InstrumentType = "option";
        shortPosition.ContractMultiplier = 100;
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 11, 30), Candle, "intraday", 2, []);
        var text = TelegramMessageFormatting.Render(TelegramPortfolioMessages.PaperRun(Book(), run, [missing, shortPosition], 1000)).Text;
        Assert.Contains("Entries (0)\nNone.", text);
        Assert.Contains("Exits (0)\nNone.", text);
        Assert.Contains("SL updates (0)\nNone.", text);
        Assert.Contains("Mark: unavailable", text);
        Assert.Contains("Equity at last recorded marks: unavailable", text);
        Assert.Contains("Total risk % unavailable", text);
        Assert.Contains("unbounded/undefined-risk position", text);
        Assert.Contains("SL: not Swing-managed", text);
        Assert.DoesNotContain("Total defined open risk: USD 0.00", text);
    }

    [Fact]
    public void EmptyPositionsAndSummerTimezoneHaveExplicitValues()
    {
        var summer = new DateTimeOffset(2026, 7, 6, 14, 0, 0, TimeSpan.Zero);
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 7, 6), summer, "morning", 2, []);
        var text = TelegramMessageFormatting.Render(TelegramPortfolioMessages.PaperRun(Book(), run, [], 1000)).Text;
        Assert.Contains("Completed candle ending: 2026-07-06 10:00 -04:00", text);
        Assert.Contains("Current positions after run (0)\nNone.", text);
        Assert.Contains("Total defined open risk: USD 0.00 (0.00% of marked equity)", text);
        var india = TelegramPortfolioMessages.PaperRun(Book("india"), run, [], 1000);
        Assert.Contains("Completed candle ending: 2026-07-06 19:30 +05:30", india);
        Assert.Contains("Cash: INR 1000.00", india);
    }

    [Fact]
    public void PlansShowEntryBandSlSizingValidityAndConservativeRiskCeiling()
    {
        var plan = new TelegramWatchlistPlan("PICKED", 100, 102, 95, 10, new(2026, 12, 1), new(2026, 12, 14), "active");
        var text = TelegramMessageFormatting.Render(TelegramPortfolioMessages.WatchlistPlans([plan], "INR")).Text;
        Assert.Contains("Prices in INR; not orders", text);
        Assert.Contains("PICKED\nEntry band: 100.00 - 102.00\nInitial SL: 95.00\nQuantity cap: 10\nRisk at cap: INR 71.97", text);
        Assert.Contains("Valid: 2026-12-01 to 2026-12-14\nStatus: active", text);
        Assert.Contains("Actual size is capped by cash and risk rules", text);
    }

    [Fact]
    public void MultipartMessagesRespectStorageLimitsAndPreserveAllDetailsIncludingSurrogatePairs()
    {
        var positions = Enumerable.Range(0, 80).Select(i => Position($"STOCK{i:D3}", 3, 101, 95, 303.303m, 101)).ToArray();
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 11, 30), Candle, "intraday", 2, []);
        var text = TelegramPortfolioMessages.PaperRun(Book(), run, positions, 1000);
        const string prefix = "[US Swing] ";
        var parts = TelegramPortfolioMessages.Split(text, TelegramPortfolioMessages.OutboxLimit - prefix.Length, "PAPER run");
        Assert.True(parts.Count > 1);
        Assert.All(parts, part => Assert.InRange((prefix + part).Length, 1, 1600));
        Assert.All(parts, part => Assert.DoesNotContain("**", TelegramMessageFormatting.Render(part).Text));
        Assert.Equal(text, string.Concat(parts.Select(part => part[(part.IndexOf('\n') + 1)..])));
        var unicode = new string('A', 257) + "\uD83D\uDE00" + new string('B', 600);
        var unicodeParts = TelegramPortfolioMessages.Split(unicode, 300, "PAPER run");
        var bodies = unicodeParts.Select(part => part[(part.IndexOf('\n') + 1)..]).ToArray();
        Assert.Equal(unicode, string.Concat(bodies));
        Assert.All(bodies, body =>
        {
            Assert.False(char.IsLowSurrogate(body[0]));
            Assert.False(char.IsHighSurrogate(body[^1]));
        });
        Assert.Throws<ArgumentException>(() => TelegramPortfolioMessages.Split("", 300, "PAPER"));
    }
}
