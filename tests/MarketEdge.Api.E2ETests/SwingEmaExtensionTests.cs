using System.Text.Json;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class SwingEmaExtensionTests
{
    private static readonly DateOnly First = new(2024, 1, 1);

    private static SwingPortfolioContextService.RawBar Bar(int day, decimal close) =>
        new(First.AddDays(day), close, close + 1, close - 1, close, 1000);

    private static SwingPortfolioCandidate Project(SwingPortfolioContextService.RawBar[] bars, bool intraday = false) =>
        SwingPortfolioContextService.Project(new("FIXTURE", "Test", "Test", new(1, "2024-W01", "new", 1, 5m, 1, null),
            bars, [new(1, 2, First, "SETUP", null, null, null, null, null, null, null, null, null)], null, [], [], null),
            bars[^1].BarDate, intraday);

    [Theory]
    [InlineData(111, 102, 8.8235)]
    [InlineData(89, 98, -9.1837)]
    [InlineData(100, 100, 0)]
    [InlineData(210, 120, 75)]
    public void SignedExtensionIsAdvisoryAndUsesTheLastCompletedBar(int close, int expectedEma, double expectedPct)
    {
        var bars = Enumerable.Range(0, 10).Select(i => Bar(i, 100)).Append(Bar(10, close)).ToArray();
        foreach (var row in new[] { Project(bars), Project([.. bars, Bar(11, 999)], intraday: true) })
        {
            Assert.Equal((decimal)expectedEma, row.Ema10);
            Assert.Equal((decimal)expectedPct, row.CloseVsEma10Pct);
            Assert.Equal((decimal)close, row.Ema10ReferenceClose);
            Assert.Equal(First.AddDays(10), row.Ema10AsOf);
            var shortlist = PortfolioService.BuildPlanningShortlist(new("us", First.AddDays(10), true, [row], []));
            Assert.Contains(row.Ticker, shortlist.Candidates.Keys); // Even a +75% extension is not a veto.
            var averages = JsonSerializer.SerializeToElement(Assert.Single(shortlist.Rows), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .GetProperty("movingAverages");
            Assert.Equal((decimal)expectedPct, averages.GetProperty("closeVsEma10Pct").GetDecimal());
        }
    }

    [Fact]
    public void EmaRequiresTenUsableCompletedClosesAfterAnInvalidBar()
    {
        var bars = Enumerable.Range(0, 20).Select(i => Bar(i, 100)).ToArray();
        bars[10] = bars[10] with { Close = null };
        var missing = Project(bars);
        Assert.Null(missing.Ema10);
        Assert.Null(missing.Ema10AsOf);
        Assert.Null(missing.Ema10ReferenceClose);
        Assert.Null(missing.CloseVsEma10Pct);
        Assert.Contains("insufficient_ema10_history", missing.MissingEvidence);
        Assert.Contains(missing.Ticker, PortfolioService.BuildPlanningShortlist(new("india", bars[^1].BarDate, true, [missing], [])).Candidates.Keys);
        var seeded = Project([.. bars, Bar(20, 110)]);
        Assert.Equal(101m, seeded.Ema10);
        Assert.Equal(8.9109m, seeded.CloseVsEma10Pct);
    }
}
