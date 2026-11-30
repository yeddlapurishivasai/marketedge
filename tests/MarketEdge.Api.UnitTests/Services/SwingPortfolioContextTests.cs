using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketEdge.Api.UnitTests.Services;

public class SwingPortfolioContextTests
{
    [Fact]
    public async Task AvailableContextRequiresSqlServer()
    {
        await using var db = new MarketEdgeDbContext(new DbContextOptionsBuilder<MarketEdgeDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var result = await new SwingPortfolioContextService(db).BuildAsync("us", new(2026, 11, 25), DateTimeOffset.UtcNow, default);

        Assert.False(result.Ready);
        Assert.Contains("session_context_requires_sql_server", result.Blockers);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void FullIndicatorsUseMoreHistoryThanTheChronologicalChart()
    {
        var bars = Enumerable.Range(1, 200).Select(i => Bar(i, i + 10)).ToArray();
        var row = SwingPortfolioContextService.Project(Raw(bars));

        Assert.Equal(205.5m, row.Sma10);
        Assert.Equal(200.5m, row.Sma20);
        Assert.Equal(185.5m, row.Sma50);
        Assert.Equal(110.5m, row.Sma200);
        Assert.Equal(200.5m, row.Ema20);
        Assert.Equal(60, row.Candles.Count);
        Assert.Equal(bars[140].BarDate.ToString("yyyy-MM-dd"), row.Candles[0][0]);
        Assert.Equal(bars[^1].BarDate.ToString("yyyy-MM-dd"), row.Candles[^1][0]);
        Assert.Equal(1m, row.VolumeRatio20);
        Assert.Empty(row.ConfirmedSwingLows);
    }

    [Fact]
    public void IntradayBarIsVisibleButDoesNotConfirmDailyIndicators()
    {
        var bars = Enumerable.Range(1, 11).Select(i => Bar(i, i + 10)).ToArray();
        var row = SwingPortfolioContextService.Project(Raw(bars), bars[^1].BarDate, isIntraday: true);

        Assert.Equal(15.5m, row.Sma10);
        Assert.Equal(11, row.Candles.Count);
        Assert.Contains("session_bar_provisional", row.MissingEvidence);
    }

    [Fact]
    public void SwingLowsRequireTwoValidBarsAfterPivotAndRejectTies()
    {
        var bars = new[] { 10, 9, 6, 8, 11, 12, 12, 9, 6, 6, 9, 5, 10 }
            .Select((low, i) => Bar(i, low + 1)).ToArray();
        var row = SwingPortfolioContextService.Project(Raw(bars));
        var confirmed = Assert.Single(row.SwingLowEvidence);

        Assert.Equal(bars[2].BarDate, confirmed.PivotSession);
        Assert.Equal(bars[4].BarDate, confirmed.ConfirmedSession);
        Assert.Equal(6m, row.ConfirmedSwingLows[confirmed.Id]);
        Assert.Contains("incomplete_60_bar_history", row.MissingEvidence);

        bars[3] = bars[3] with { Close = null };
        row = SwingPortfolioContextService.Project(Raw(bars));
        Assert.Empty(row.ConfirmedSwingLows);
        Assert.Null(row.Sma10);
        Assert.Contains("invalid_historical_ohlcv", row.MissingEvidence);
    }

    private static SwingPortfolioContextService.RawBar Bar(int index, int close) =>
        new(new DateOnly(2024, 1, 1).AddDays(index), close, close + 1, close - 1, close, 1000);

    private static SwingPortfolioContextService.RawCandidate Raw(SwingPortfolioContextService.RawBar[] bars) =>
        new("TEST", "Test Company", "Test Sector", new(123, "2024-W01", "new", 1, 10m, 1, null),
            bars, [], null, [], [], null);
}
