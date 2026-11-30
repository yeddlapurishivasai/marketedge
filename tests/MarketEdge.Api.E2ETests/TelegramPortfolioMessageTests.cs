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
            new("entry", "within_entry_band", "ENTRY", entered.Id, 3, 101, Stop: 95),
            new("exit", "stop_exit", "EXIT", exited.Id, 5, 99, RealizedPnl: -6),
            new("stop_move", "protect_profit", "HOLD", held.Id, Price: 110, PreviousStop: 98, Stop: 102),
            new("skip", "outside_entry_band", "WAITING")
        ]);
        var text = TelegramPortfolioMessages.PaperRun(Book(), run, [entered, held, exited], 1000m);
        Assert.Contains("Completed candle ending: 2026-11-30 10:00 -05:00", text);
        Assert.Contains("Entries (1):\nENTRY: 3 @ 101.00; initial SL 95.00; entry band met.", text);
        Assert.Contains("EXIT: 5 @ 99.00; SL was 97.00; realized P&L -6.00; SL hit.", text);
        Assert.Contains("HOLD: SL 98.00 -> 102.00; mark 110.00; profit protection.", text);
        Assert.Contains("Current positions after run (2):", text);
        var after = text[(text.IndexOf("Current positions after run", StringComparison.Ordinal))..];
        Assert.DoesNotContain("EXIT:", after);
        Assert.Contains("HOLD: long 2; entry 100.00; mark 110.00; SL 102.00", after);
        Assert.Contains("Total defined open risk: USD 18.588", text);
        Assert.Contains("equity at last recorded marks: USD 1523.00", text);
        Assert.Contains("realized P&L this run: -6.00", text);
        Assert.Contains("WAITING: outside planned entry band.", text);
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
        var text = TelegramPortfolioMessages.PaperRun(Book(), run, [missing, shortPosition], 1000);
        Assert.Contains("Entries (0): none", text);
        Assert.Contains("Exits (0): none", text);
        Assert.Contains("SL updates (0): none", text);
        Assert.Contains("mark unavailable", text);
        Assert.Contains("equity at last recorded marks: unavailable", text);
        Assert.Contains("total risk % unavailable", text);
        Assert.Contains("unbounded/undefined-risk position", text);
        Assert.Contains("SL not Swing-managed", text);
        Assert.DoesNotContain("Total defined open risk: USD 0.00", text);
    }

    [Fact]
    public void EmptyPositionsAndSummerTimezoneHaveExplicitValues()
    {
        var summer = new DateTimeOffset(2026, 7, 6, 14, 0, 0, TimeSpan.Zero);
        var run = new SwingRunResult("processed", Guid.NewGuid(), new(2026, 7, 6), summer, "morning", 2, []);
        var text = TelegramPortfolioMessages.PaperRun(Book(), run, [], 1000);
        Assert.Contains("Completed candle ending: 2026-07-06 10:00 -04:00", text);
        Assert.Contains("Current positions after run (0): none", text);
        Assert.Contains("Total defined open risk: USD 0.00 (0.00% of marked equity)", text);
        var india = TelegramPortfolioMessages.PaperRun(Book("india"), run, [], 1000);
        Assert.Contains("Completed candle ending: 2026-07-06 19:30 +05:30", india);
        Assert.Contains("Cash: INR 1000.00", india);
    }

    [Fact]
    public void PlansShowEntryBandSlSizingValidityAndConservativeRiskCeiling()
    {
        var plan = new TelegramWatchlistPlan("PICKED", 100, 102, 95, 10, new(2026, 12, 1), new(2026, 12, 14), "active");
        var text = TelegramPortfolioMessages.WatchlistPlans([plan], "INR");
        Assert.Contains("prices in INR; not orders", text);
        Assert.Contains("PICKED: entry 100.00-102.00; SL 95.00; qty <= 10; risk at cap INR 71.97", text);
        Assert.Contains("valid 2026-12-01 to 2026-12-14; status active", text);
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
