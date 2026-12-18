using FluentAssertions;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class SpreadCostsTests
{
    private static readonly DateOnly Today = new(2026, 12, 15);

    [Fact]
    public void FourOrdersUseExchangeSpecificFeesGstSellTaxAndBuyStamp()
    {
        var nfo = SpreadCosts.Resolve("NIFTY50", Today, Today, new())!;
        var bfo = SpreadCosts.Resolve("SENSEX", Today, Today, new())!;
        // NFO entry: 40 + 5.33 + .02 + 8.16 GST + 18 STT. Exit: 40 + 3.91 + .01 + 7.91 GST + 3 STT.
        nfo.RoundTrip(12000, 3000, 9000, 2000).Should().Be(126.34m);
        bfo.RoundTrip(12000, 3000, 9000, 2000).Should().Be(125.42m);
        // Swap ₹100k from the sell side to buy: ₹150 less STT but ₹3 more stamp.
        (nfo.RoundTrip(101000, 1000, 9000, 2000) - nfo.RoundTrip(1000, 101000, 9000, 2000)).Should().Be(147);
        nfo.Settlement(12000, 3000, 0).Should().Be(95.11m);
        nfo.Settlement(12000, 3000, 3000).Should().Be(123.71m);
    }

    [Fact]
    public void BlocksUnknownScheduleAndExpiriesBeyondReview()
    {
        var end = new DateOnly(2027, 3, 31);
        SpreadCosts.Resolve("NIFTY50", Today, end, new()).Should().NotBeNull();
        SpreadCosts.Resolve("NIFTY50", Today.AddDays(-1), end, new()).Should().BeNull();
        SpreadCosts.Resolve("SENSEX", Today, end.AddDays(1), new()).Should().BeNull();
        SpreadCosts.Resolve("OTHER", Today, end, new()).Should().BeNull();
    }

    [Fact]
    public void DatedOverrideReplacesAllChargesOncePerLegAndNeverSilentlyFallsBack()
    {
        SpreadCosts? Override(decimal? cost, DateOnly? date) => SpreadCosts.Resolve("NIFTY50", Today, Today,
            new() { CostPerLeg = cost, CostOverrideAsOf = date });
        var valid = Override(50.25m, Today.AddDays(-30))!;
        valid.RoundTrip(12000, 3000, 9000, 2000).Should().Be(100.50m);
        valid.Settlement(12000, 3000, 3000).Should().Be(100.50m);
        foreach (var date in new DateOnly?[] { null, Today.AddDays(-31), Today.AddDays(1) })
            Override(50, date).Should().BeNull();
        foreach (var fee in new decimal?[] { null, -1, 0, 1.001m, decimal.MaxValue })
            Override(fee, Today).Should().BeNull();
    }
}
