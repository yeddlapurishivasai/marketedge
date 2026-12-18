using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using static MarketEdge.Api.Services.IndexLevelCalculator;
using static MarketEdge.Api.UnitTests.Services.OptionFixture;

namespace MarketEdge.Api.UnitTests.Services;

internal static class OptionFixture
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-08T11:00:00+05:30");
    internal static readonly DateTimeOffset Close = Now.AddHours(4.5);
    internal static readonly AnalysisSlot Weekly = new("W1", 5, new(2026, 12, 15), Close.AddDays(7), 6, null, null);
    internal static OptionsSettings Settings(decimal? costs = 10) =>
        new() { RiskFreeRate = 0, DividendYield = 0, CostPerLeg = costs };

    internal static DerivativeBook Book(string kind, int strike, decimal mid) =>
        new($"NFO:NIFTY26D15{strike}{kind}", Weekly.Expiry!.Value, kind, strike, 50, 0.05m,
            mid - 0.05m, mid + 0.05m, 50, 50, mid, 500, 500, Now, Now);

    internal static Bar[] Bars(DateTimeOffset at, int minutes, int range) =>
        Enumerable.Range(1, 6).Reverse().Select(i => new Bar(at.AddMinutes(-i * minutes),
            25050 + range, 25050 - range, 25050)).ToArray();

    internal static AnalysisInputs Capture()
    {
        var future = Book("FUT", 0, 25050) with { Symbol = "NFO:NIFTY26DECFUT", Expiry = new(2026, 12, 29) };
        var sessions = Enumerable.Range(0, 8).Select(i => new OptionsExchangeSession
        {
            SessionDate = DateOnly.FromDateTime(Now.AddDays(i).Date),
            IsTradingDay = Now.AddDays(i).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
            OpenTime = new(9, 15), CloseTime = new(15, 30)
        }).ToDictionary(s => s.SessionDate);
        // Rounded worker premiums, zero rate/yield, 20% call IV and 21% downside IV.
        DerivativeBook[] books = [Book("CE", 25000, 279.90m), Book("PE", 25000, 279.90m),
            Book("CE", 25400, 126.10m), Book("CE", 25500, 100.30m),
            Book("PE", 24500, 106.75m), Book("PE", 24600, 134.15m),
            Book("CE", 25800, 46.80m), Book("CE", 25900, 35.35m),
            Book("PE", 24200, 49.40m), Book("PE", 24000, 27.35m), future];
        return new("NIFTY50", new(25000, Now, "live", [], [], [], null, null), Now, Close, "Today", [Weekly],
            books, [], [], Bars(Now, 5, 10), Bars(Now, 15, 20), future.Symbol, sessions, Now.UtcDateTime);
    }
}

public sealed class OptionPricingTests
{
    [Fact]
    public void InvertsWorkerEuropeanPricesAndMatchesAllFiveGreeksPerUnit()
    {
        // options_engine.py european_price / european_greeks: S=K=100, ACT/365=1, r=.05, q=.02, sigma=.2.
        var input = Capture();
        var slot = Weekly with { TargetAt = Now.AddDays(365), Expiry = DateOnly.FromDateTime(Now.AddDays(365).Date) };
        DerivativeBook Pair(string kind, decimal price) => Book(kind, 100, price) with
        {
            Expiry = slot.Expiry!.Value, Bid = price - 0.000001m, Ask = price + 0.000001m, TickSize = 0.000001m
        };
        input = input with { Levels = input.Levels with { Spot = 100 }, Books = [Pair("CE", 9.227006m), Pair("PE", 6.330081m)] };
        var m = OptionPricing.Price(input, slot, new() { RiskFreeRate = 0.05m, DividendYield = 0.02m }).Metrics;
        m.Forward!.Value.Should().BeApproximately(103.045453m, 0.000002m);
        m.AtmIvPct!.Value.Should().BeApproximately(20, 0.000002m);
        var c = m.Call!.Greeks!;
        var p = m.Put!.Greeks!;
        c.Delta.Should().BeApproximately(0.586851146m, 0.0000001m);
        p.Delta.Should().BeApproximately(-0.393347527m, 0.0000001m);
        c.Gamma.Should().BeApproximately(0.018950579m, 0.0000001m);
        p.Gamma.Should().BeApproximately(c.Gamma, 0.0000001m);
        c.Theta.Should().BeApproximately(-0.013943339m, 0.0000001m);
        p.Theta.Should().BeApproximately(-0.006283751m, 0.0000001m);
        c.Vega.Should().BeApproximately(0.379011575m, 0.0000001m);
        p.Vega.Should().BeApproximately(c.Vega, 0.0000001m);
        c.Rho.Should().BeApproximately(0.494581091m, 0.0000001m);
        p.Rho.Should().BeApproximately(-0.456648333m, 0.0000001m);
    }

    [Fact]
    public void WeeklyUsesParityNotMonthlyFutureAndSeparatesStraddleFromIvMoveAndMatchedSkew()
    {
        var m = OptionPricing.Price(Capture(), Weekly, Settings()).Metrics;
        m.Forward.Should().Be(25000);
        m.BasisPoints.Should().Be(50);
        m.Straddle.Should().Be(559.80m);
        m.PremiumDifference.Should().Be(0);
        m.ImpliedMove!.Value.Should().BeApproximately(701.6m, 0.1m);
        m.ImpliedMovePct!.Value.Should().BeApproximately(2.8065m, 0.001m);
        m.SkewIvPoints!.Value.Should().BeApproximately(1, 0.01m);
        m.WingPriceDifference!.Value.Should().BeInRange(7, 10);
        m.Limitation.Should().BeNull();
    }

    [Fact]
    public void DiscardsAsynchronousWingSkewWithoutSuppressingIndependentAtmQuotes()
    {
        var input = Capture();
        var older = Now.AddSeconds(-10);
        input = input with
        {
            Levels = input.Levels with { SpotObservedAt = Now.AddSeconds(-5) },
            Books = input.Books.Select(b => b.Strike == 25400 ? b with
                { ObservedAt = older, LastTradeAt = older } : b).ToArray()
        };
        var m = OptionPricing.Price(input, Weekly, Settings()).Metrics;
        m.AtmIvPct.Should().NotBeNull();
        m.SkewIvPoints.Should().BeNull();
        m.WingPriceDifference.Should().BeNull();
        m.Limitation.Should().Contain("25-delta");
    }

    [Fact]
    public void ListedAtmUsesNearestPairToSameDatedFutureRatherThanSpot()
    {
        var input = Capture();
        var future = Book("FUT", 0, 25080);
        input = input with { Books = [.. input.Books, future, Book("PE", 25100, 331), Book("CE", 25100, 231)] };
        var m = OptionPricing.Price(input, Weekly, Settings()).Metrics;
        m.AtmStrike.Should().Be(25100);
        m.Forward.Should().Be(25080);
        m.PremiumDifference.Should().Be(-100);
    }

    [Fact]
    public void MissingInputsKeepIndependentEvidenceButNeverCreateZeroAssumptions()
    {
        var input = Capture();
        var m = OptionPricing.Price(input, Weekly, new()).Metrics;
        m.Straddle.Should().Be(559.8m);
        m.Forward.Should().BeNull();
        m.AtmIvPct.Should().BeNull();
        m.Limitation.Should().Contain("rate");
        foreach (var target in new DateTimeOffset?[] { null, Now.AddSeconds(59), Now.AddMinutes(-1) })
        {
            var slot = Weekly with { Expiry = new(2026, 12, 8), TargetAt = target };
            var partial = OptionPricing.Price(input with
            {
                Books = input.Books.Select(b => b with { Expiry = slot.Expiry.Value }).ToArray()
            }, slot, Settings()).Metrics;
            partial.Straddle.Should().Be(559.8m);
            partial.Call!.Greeks.Should().BeNull();
            partial.Limitation.Should().Contain("settlement");
        }
        var empty = OptionPricing.Price(input with { Books = [] }, Weekly, Settings()).Metrics;
        empty.Expiry.Should().Be(Weekly.Expiry!.Value);
        empty.Straddle.Should().BeNull();
        empty.Limitation.Should().Contain("ATM");
    }

    [Theory]
    [InlineData(26000)] // Above no-arbitrage bound.
    [InlineData(15000)] // Within bounds, but cannot be repriced even at 800% IV.
    public void RejectsInvalidOrUnbracketedIvWithoutLosingValidPut(int price)
    {
        var input = Capture() with { Books = [Book("CE", 25000, price), Book("PE", 25000, 279.9m)] };
        var m = OptionPricing.Price(input, Weekly, Settings()).Metrics;
        m.Call!.Greeks.Should().BeNull();
        m.Put!.Greeks.Should().NotBeNull();
        m.ImpliedMove.Should().BeNull();
        m.Limitation.Should().Contain("bounds");
    }

    [Fact]
    public void RejectsStaleSkewedCrossedWideOrUndersizedBooksAndNeverFallsBackToLiveLast()
    {
        var input = Capture();
        var b = Book("CE", 25000, 100);
        DerivativeBook[] invalid = [b with { Bid = 101 }, b with { Bid = 70 }, b with { BidSize = 49 },
            b with { Bid = null, Ask = null }, b with { LastTradeAt = Now.AddSeconds(-61) },
            b with { ObservedAt = Now.AddSeconds(1) }, b with { ObservedAt = Now.AddSeconds(-6), LastTradeAt = Now.AddSeconds(-6) },
            b with { OpenInterest = 0 }, b with { Volume = null }, b with { Symbol = "NFO:NIFTYBANK26D1525000CE" }];
        foreach (var bad in invalid) OptionPricing.Quote(input, bad).Should().BeNull();
        OptionPricing.Quote(input, b with { LastTradeAt = Now.AddSeconds(-60), Bid = 90, Ask = 110 }).Should().Be(100);
    }
}
