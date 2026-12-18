using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class CreditSpreadTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-15T11:00:00+05:30");
    private static readonly DateTimeOffset Close = Now.AddHours(4.5);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now.Date);
    private static readonly RangeOutlook Forecast = new("day-expiry", "Today", Close, new(25850, 26150),
        new(25980, 26020), "Neutral", 20);

    private static AnalysisInputs Snapshot(int basis = 50, bool carry = false)
    {
        var end = carry ? Close.AddDays(7) : Close;
        var expiry = DateOnly.FromDateTime(end.Date);
        var slot = new AnalysisSlot("W1", 5, expiry, end, carry ? 6 : 1, null, null);
        var sessions = Enumerable.Range(-14, 22).Select(i => new OptionsExchangeSession
        {
            SessionDate = Today.AddDays(i), OpenTime = new(9, 15), CloseTime = new(15, 30),
            IsTradingDay = Today.AddDays(i).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
        }).ToDictionary(s => s.SessionDate);
        var daily = sessions.Values.Where(s => s.IsTradingDay && s.SessionDate < Today)
            .Select(s => new Bar(new(s.SessionDate.ToDateTime(TimeOnly.MinValue), Now.Offset),
                26100, 25900, 26000, 26001)).ToArray();
        var future = 26000 + basis;
        Bar[] Bars(DateTimeOffset at, int minutes, int count) => Enumerable.Range(1, count).Reverse()
            .Select(i => new Bar(at.AddMinutes(-i * minutes), future + 5, future - 5, future, future)).ToArray();
        DerivativeBook Book(string side, int strike, decimal mid) => OptionFixture.Book(side, strike, mid) with
        {
            Symbol = $"NFO:NIFTY26D{expiry.Day}{strike}{side}", Expiry = expiry, ObservedAt = Now, LastTradeAt = Now
        };
        var fut = Book("FUT", 0, future) with { Symbol = "NFO:NIFTY26DECFUT", Expiry = new(2026, 12, 29) };
        DerivativeBook[] books = carry
            ? [fut, Book("CE", 27000, 66.90m), Book("CE", 27300, 34.95m)]
            : [fut, Book("CE", 26200, 14.15m), Book("CE", 26400, 1.20m),
                Book("PE", 25800, 13.80m), Book("PE", 25600, 1.10m)];
        return new("NIFTY50", new(26000, Now, "live", [], [], [], null, null), Now, Close, "Today", [slot],
            books, daily, [], Bars(Now, 5, 21), [.. Bars(Close.AddDays(-1), 15, 25), .. Bars(Now, 15, 7)],
            fut.Symbol, sessions, Now.UtcDateTime);
    }

    private static SpreadSide Select(AnalysisInputs input, string side = "CE", RangeOutlook? calculated = null,
        RangeOutlook? ai = null, decimal? delta = null, decimal? stop = null, decimal? fee = 10,
        bool intraday = false)
    {
        var slot = input.Slots.Single();
        var carry = slot.TargetAt != Close && !intraday;
        var target = carry ? slot.TargetAt!.Value : Close;
        var outlook = Forecast with { Role = carry ? "expiry" : intraday ? "day" : "day-expiry", TargetAt = target };
        var settings = new OptionsSettings { RiskFreeRate = 0, DividendYield = 0,
            CostPerLeg = fee, CostOverrideAsOf = fee == null ? null : Today };
        var priced = OptionPricing.Price(input, slot, settings);
        if (delta != null) priced = priced with
        {
            Options = priced.Options.Select(o => o.Book.Kind != side ? o : o with
            { Metric = o.Metric with { Greeks = o.Metric.Greeks! with { Delta = delta.Value } } }).ToArray()
        };
        var future = input.Books.Single(b => b.Kind == "FUT");
        var price = future.Last!.Value;
        var exit = new FuturesExit(future.Symbol, future.Expiry, side == "PE" ? stop ?? price - 12 : 0,
            side == "CE" ? stop ?? price + 12 : 0, carry ? 15 : 5, target.AddMinutes(-15));
        return CreditSpreads.Select(input, slot, priced, settings, side, calculated ?? outlook, ai ?? outlook, exit);
    }

    [Theory]
    [InlineData("CE", 50, 26200, 26400, 617.50, 403.71367)]
    [InlineData("CE", -50, 26200, 26400, 617.50, 403.71367)]
    [InlineData("PE", 50, 25800, 25600, 605, 399.09638)]
    [InlineData("PE", -50, 25800, 25600, 605, 399.09638)]
    public void PricesOneSideAtBidAskAndRepricesBothLegsAtBasisAdjustedStop(string side, int basis,
        int sell, int buy, double credit, double stressedLoss)
    {
        var input = Snapshot(basis);
        input = input with { Books = input.Books.Where(b => b.Kind == side || b.Kind == "FUT").ToArray() };
        var estimate = Select(input, side).Pair!;
        estimate.Sell.Should().Be(sell);
        estimate.Buy.Should().Be(buy);
        estimate.EstimatedCosts.Should().Be(25); // 2 × ₹10 fees plus one tick per exit leg × 50.
        estimate.NetCredit.Should().Be((decimal)credit);
        estimate.MaxLoss.Should().Be(200 * 50 - (decimal)credit - 5);
        estimate.Reward.Should().BeApproximately((decimal)credit - 2.5m, 0.01m);
        // Independent BSM: 12-point stop + 5 candle + 13 basis, +2/+1 IV points, double crossing & ticks.
        estimate.StressedLoss.Should().BeApproximately((decimal)stressedLoss, 0.001m);
        estimate.RewardRisk.Should().Be(estimate.Reward / estimate.StressedLoss);
        Select(input with { Books = input.Books.Reverse().ToArray() }, side).Pair.Should().Be(estimate);
        Select(input, side, stop: sell + basis).Reason.Should().Contain("outside");
    }

    [Fact]
    public void LiveScreenRequiresActivationAndTwoCurrentForecastsButNotAnOppositeSide()
    {
        var input = Snapshot();
        var slot = input.Slots[0];
        var settings = new OptionsSettings { RiskFreeRate = 0, DividendYield = 0, CostPerLeg = 10, CostOverrideAsOf = Today };
        var price = OptionPricing.Price(input, slot, settings);
        var stops = TrendStops.Build(input, slot, [Forecast], Now).Single();
        var unavailable = stops with { Put = stops.Put with { Status = "breached", Reason = "Breach" } };
        // A missing forward must block a pair even with otherwise complete wing evidence.
        var priced = price with { Metrics = price.Metrics with { Forward = 26000 } };
        TargetStops Screen(DateTimeOffset now, PricedExpiry evidence) =>
            IndexAnalysisService.Screen(input, slot, settings, evidence, Forecast, Forecast, unavailable, now);
        Screen(Now, priced).Call.Spread!.Reason.Should().Contain("validation");
        settings.EnableSpreadReferences = true;
        Screen(Now, price with { Metrics = price.Metrics with { Forward = null } }).Call.Spread!.Pair.Should().BeNull();
        var result = Screen(Now, priced);
        result.Put.Spread!.Pair.Should().BeNull();
        result.Call.Spread!.Pair!.Sell.Should().Be(26200);
        Screen(Now.AddSeconds(60), priced).Call.Spread!.Pair.Should().BeNull();
        var sensex = input with
        {
            IndexCode = "SENSEX", StopFuture = "BFO:SENSEX26DECFUT",
            Books = input.Books.Select(b => b with { Symbol = b.Symbol.Replace("NFO:NIFTY", "BFO:SENSEX") }).ToArray()
        };
        var pair = Select(sensex, "PE", fee: null).Pair!;
        pair.ShortSymbol.Should().StartWith("BFO:SENSEX");
        pair.HedgeSymbol.Should().StartWith("BFO:SENSEX");
        pair.RewardRisk.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public void Rejects25900PeWithinCalculatedTravelAndEqualityWithEitherBoundary()
    {
        var input = Snapshot();
        var sell = input.Books.Single(b => b.Strike == 25800);
        var inside = sell with { Strike = 25900, Symbol = "NFO:NIFTY26D1525900PE" };
        input = input with { Books = input.Books.Select(b => b == sell ? inside : b).ToArray() };
        var calculated = Forecast with { Travel = new(25835.08m, 26295.43m) };
        var ai = Forecast with { Travel = new(25922.67m, 26183.07m) };
        Select(input, "PE", calculated, ai, -0.15m).Reason.Should().Contain("outside");
        var boundary = Forecast with { Travel = new(25900, 26200) };
        Select(input, "PE", ai, boundary, -0.15m).Reason.Should().Contain("outside");
        Select(input, "CE", boundary).Reason.Should().Contain("outside");
    }

    [Fact]
    public void IncludesDeltaAndRewardRiskEqualityButNeverRoundsUpOrDividesByZero()
    {
        var input = Snapshot();
        Select(input, delta: 0.15m).Pair.Should().NotBeNull();
        Select(input, delta: 0.150001m).Pair.Should().BeNull();
        CreditSpreads.Qualifies(100, 100).Should().BeTrue();
        CreditSpreads.Qualifies(99.999999m, 100).Should().BeFalse();
        CreditSpreads.Qualifies(100, 0).Should().BeFalse();
        CreditSpreads.Qualifies(100, 0.000001m).Should().BeFalse();
        CreditSpreads.Qualifies(0, 1).Should().BeFalse();
    }

    [Fact]
    public void ComparesProtectiveWidthsByRewardRiskNotFirstHedgeOrMaximumCredit()
    {
        var input = Snapshot();
        var sold = input.Books.Single(b => b.Strike == 26200);
        var future = input.Books.Single(b => b.Kind == "FUT");
        DerivativeBook Hedge(int strike, decimal mid) => sold with
        {
            Symbol = $"NFO:NIFTY26D15{strike}CE", Strike = strike, Last = mid, Bid = mid - .05m, Ask = mid + .05m
        };
        var closer = Hedge(26250, 8.30m);
        var wider = Hedge(26450, .55m);
        var best = Select(input).Pair!;
        foreach (var other in new[] { closer, wider })
        {
            var alternative = Select(input with { Books = [future, sold, other] }).Pair!;
            alternative.RewardRisk.Should().BeLessThan(best.RewardRisk);
        }
        Select(input with { Books = [closer, .. input.Books, wider] }).Pair.Should().Be(best);
    }

    [Fact]
    public void UsesWorstForecastCloseAndDoesNotTreatIntradayAsExpiry()
    {
        var input = Snapshot();
        var adverse = Forecast with { Close = new(26100, 26140) };
        var baseline = Select(input).Pair!;
        var conservative = Select(input, ai: adverse).Pair!;
        conservative.Reward.Should().BeLessThan(baseline.Reward);
        Select(input, calculated: adverse).Pair.Should().Be(conservative);
        Select(Snapshot(carry: true), intraday: true).Reason.Should().Contain("1:1");
    }

    [Fact]
    public void CarryUsesFifteenMinuteHistoryAndObservedGapsAndCharges()
    {
        var input = Snapshot(carry: true) with { Future5 = [] };
        var result = Select(input).Pair!;
        result.Reward.Should().BeApproximately(1565, 0.001m);
        result.StressedLoss.Should().BeApproximately(730.3772m, 0.001m);
        Select(input, fee: null).Pair!.Reward.Should().BeLessThan(result.Reward);
        Select(input with { Daily = [] }).Reason.Should().Contain("history");
        Select(input with { Future15 = [] }).Reason.Should().Contain("history");
        Select(input with { Daily = input.Daily.Select(d => d with { Open = 26100 }).ToArray() })
            .Pair!.StressedLoss.Should().BeGreaterThan(result.StressedLoss);
    }

    [Fact]
    public void RefusesMissingProtectionInvalidLiquidityAndUnverifiedInputs()
    {
        var input = Snapshot();
        var hedge = input.Books.Single(b => b.Strike == 26400);
        foreach (var bad in new[] { hedge with { Expiry = Today.AddDays(1) }, hedge with { LotSize = 25 },
            hedge with { AskSize = 49 }, hedge with { Ask = null }, hedge with { LastTradeAt = Now.AddSeconds(-61) },
            hedge with { Symbol = "BFO:SENSEX26D1526400CE" }, hedge with { Bid = 14.1m, Ask = 14.2m } })
            Select(input with { Books = input.Books.Select(b => b == hedge ? bad : b).ToArray() }).Pair.Should().BeNull();
        Select(input with { Future5 = [] }).Pair.Should().BeNull();
        Select(input with { StopFuture = "wrong-contract" }).Pair.Should().BeNull();
        Select(input with { Levels = input.Levels with { Basis = "last-session" } }).Pair.Should().BeNull();
        Select(input, ai: Forecast with { TargetAt = Close.AddDays(1) }).Pair.Should().BeNull();
        Select(input, stop: 26050).Reason.Should().Contain("crossed");
        Select(input, fee: 500).Pair.Should().BeNull();
    }
}
