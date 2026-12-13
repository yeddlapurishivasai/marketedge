using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class PortfolioEntrySizingTests
{
    [Theory]
    [InlineData(59.99, "risk_on", 20, 5)]
    [InlineData(60, "risk_on", 20, 10)]
    [InlineData(75, "risk_on", 20, 15)]
    [InlineData(90, "risk_on", 20, 20)]
    [InlineData(90, "selective_risk_on", 20, 15)]
    [InlineData(90, "caution", 20, 10)]
    [InlineData(90, "mixed", 10, 10)]
    [InlineData(90, "risk_off", 20, 0)]
    public void AllocationCapUsesConfidenceRegimeAndOwnerMaximum(
        double confidence, string regime, int maximum, decimal expected)
    {
        Assert.Equal(expected, PortfolioService.PositionAllocationPct((decimal)confidence, regime, maximum));
    }

    [Fact]
    public void AllocationMaximumRejectsInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PortfolioService.PositionAllocationPct(80m, "risk_on", 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => PortfolioService.PositionAllocationPct(101m, "risk_on", 20));
    }

    [Fact]
    public void EntryQuantityRespectsNotionalRiskCashAndPlanCeilings()
    {
        const decimal equity = 100_000m;
        var quantity = PortfolioService.EntryQuantity(100_000m, equity, 100m, 99m, 10_000, 20m);
        var entryCost = quantity * (100m + PortfolioStopRisk.FeePerShare(100m));
        var plannedLoss = PortfolioStopRisk.Amount(entryCost, quantity, 99m);

        Assert.True(quantity > 0);
        Assert.True(entryCost <= equity * 0.20m);
        Assert.True(plannedLoss <= equity * 0.02m);
        Assert.Equal(0, PortfolioService.EntryQuantity(100_000m, equity, 100m, 90m, 10_000, 0m));
    }

    [Fact]
    public void WiderStopReducesQuantityWithoutExceedingAdaptiveNotionalCap()
    {
        const decimal equity = 100_000m;
        var tightStop = PortfolioService.EntryQuantity(100_000m, equity, 100m, 99m, 10_000, 20m);
        var wideStop = PortfolioService.EntryQuantity(100_000m, equity, 100m, 80m, 10_000, 20m);

        Assert.True(tightStop > wideStop);
        Assert.True(tightStop * (100m + PortfolioStopRisk.FeePerShare(100m)) <= equity * 0.20m);
        Assert.True(wideStop * PortfolioStopRisk.Amount(100m + PortfolioStopRisk.FeePerShare(100m), 1, 80m)
            <= equity * 0.02m);
    }
}
