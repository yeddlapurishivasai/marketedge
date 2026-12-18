using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using static MarketEdge.Api.UnitTests.Services.OptionFixture;
using Bar = MarketEdge.Api.Services.IndexLevelCalculator.Bar;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class TrendStopsTests
{
    private static RangeOutlook Day => new("day", "Today", Close, new(24800, 25200), new(24900, 25100), "Neutral", 30);
    private static RangeOutlook Expiry => new("expiry", "Expiry", Weekly.TargetAt!.Value,
        new(24300, 25700), new(24600, 25500), "Neutral", 25);

    private static AnalysisInputs Session(DateTimeOffset at, int completeDays = 5)
    {
        var input = Capture();
        var sessions = input.Sessions.ToDictionary();
        var previous = new List<Bar>();
        var date = DateOnly.FromDateTime(at.Date);
        while (completeDays > 0)
        {
            date = date.AddDays(-1);
            var trading = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            sessions.Add(date, new() { SessionDate = date, IsTradingDay = trading, OpenTime = new(9, 15), CloseTime = new(15, 30) });
            if (!trading) continue;
            completeDays--;
            var start = new DateTimeOffset(date.ToDateTime(new(9, 15)), KiteRead.Ist);
            previous.InsertRange(0, Enumerable.Range(0, 25).Select(i => new Bar(start.AddMinutes(i * 15), 25090, 25010, 25050)));
        }
        Bar[] Current(int minutes, int width)
        {
            var open = Close.AddMinutes(-375);
            return Enumerable.Range(0, (int)((at - open).TotalMinutes / minutes))
                .Select(i => new Bar(open.AddMinutes(i * minutes), 25050 + width, 25050 - width, 25050)).ToArray();
        }
        return input with
        {
            Sessions = sessions, Cutoff = at, Levels = input.Levels with { SpotObservedAt = at },
            Future5 = Current(5, 10), Future15 = [.. previous, .. Current(15, 20)],
            Books = input.Books.Select(b => b with { ObservedAt = at, LastTradeAt = at }).ToArray()
        };
    }

    [Theory]
    [InlineData(7, "provisional")]
    [InlineData(19, "provisional")]
    [InlineData(20, "confirmed")]
    [InlineData(35, "confirmed")]
    public void OpeningNeedsFourCompletedBarsButNotForCarry(int minutes, string expected)
    {
        var at = Close.AddMinutes(-375 + minutes);
        var input = Session(at);
        var result = TrendStops.Build(input, Weekly, [Day, Expiry], at);
        result[0].Put.Status.Should().Be(expected);
        result[0].Call.Status.Should().Be(expected);
        result[0].Put.Level.Should().Be(25035);
        result[0].Call.Level.Should().Be(25065);
        result[0].CandleMinutes.Should().Be(5);
        result[0].ExitBy.Should().Be(Close.AddMinutes(-15));
        result[1].CandleMinutes.Should().Be(15);
        result[1].Call.Status.Should().Be("confirmed");
        result[1].Put.Level.Should().BeLessThan(result[0].Put.Level);
        result[1].Call.Level.Should().BeGreaterThan(result[0].Call.Level);
        if (expected == "provisional")
        {
            var priced = OptionPricing.Price(input, Weekly, Settings());
            var plan = IndexAnalysisService.Screen(input, Weekly, Settings(), priced, Day, Day, result[0], at);
            plan.Put.Spread!.Pair.Should().BeNull();
            plan.Put.Spread.Reason.Should().Contain("09:35");
        }
    }

    [Fact]
    public void GapBeyondPriorStructureDoesNotBecomeAConfirmedStopBeforeTheFirstClose()
    {
        var at = Close.AddMinutes(-374);
        var input = Session(at);
        var previous = AnalysisCalendar.LastClose(at, input.Sessions)!.Value;
        var opening = input with { Future5 = [new(previous.AddMinutes(-5), 25025, 25000, 25020)] };
        var result = TrendStops.Build(opening, Weekly, [Day], at).Single();
        result.Call.Code.Should().Be("gap-through");
        result.Call.Level.Should().Be(25025);
        result.Put.Status.Should().Be("provisional");
        var unknown = TrendStops.Build(input, Weekly, [Day], at).Single();
        unknown.Put.Basis.Should().Be("spot");
        unknown.Put.Reason.Should().Contain("09:20");
    }

    [Fact]
    public void PreOpenClosingCandleProvidesDatedIllustrationOnly()
    {
        var slot = Weekly with { Expiry = new(2026, 12, 9), TargetAt = Close.AddDays(1), Sessions = 1 };
        var input = Capture();
        input = input with
        {
            Books = [], ClosingFuture = new(input.StopFuture!, new(2026, 12, 29), .05m),
            Levels = input.Levels with { Basis = "last-session", SpotObservedAt = Close },
            Cutoff = Close.AddHours(16), DayTarget = slot.TargetAt, Future5 = Bars(Close, 5, 10), Future15 = []
        };
        var merged = Day with { Role = "day-expiry", TargetAt = slot.TargetAt!.Value };
        TargetStops Build(AnalysisInputs data) => TrendStops.Build(data, slot, [merged], data.Cutoff).Single();
        var result = Build(input);
        result.Put.Status.Should().Be("planning");
        result.Put.Level.Should().Be(25035);
        result.Call.Level.Should().Be(25065);
        result.ValidUntil.Should().BeNull();
        Build(input with { Future5 = input.Future5.SkipLast(1).ToArray() }).Put.Basis.Should().Be("spot");
        Build(input with { StopFuture = "BFO:SENSEX26DECFUT" }).Put.Code.Should().Be("wrong-contract");
    }

    [Fact]
    public void MissedOrBreachedIntradaySideDoesNotHideWeeklyStructure()
    {
        var at = Close.AddMinutes(-65).AddSeconds(35);
        var input = Session(at);
        var missing = TrendStops.Build(input with { Future5 = [] }, Weekly, [Day, Expiry], at);
        missing[0].Call.Code.Should().Be("5m-gap");
        missing[0].Put.Basis.Should().Be("spot");
        missing[0].Put.Level.Should().Be(Day.Travel.Low);
        missing[1].Put.Status.Should().Be("confirmed");
        var below = input.Future5[^1] with { Low = 25001, Close = 25035 };
        var result = TrendStops.Build(input with { Future5 = [.. input.Future5.SkipLast(1), below] }, Weekly, [Day, Expiry], at);
        result[0].Put.Status.Should().Be("breached");
        result[0].Put.Level.Should().Be(25035);
        result[0].Call.Status.Should().Be("confirmed");
        result[1].Put.Should().Be(missing[1].Put);
        result[1].Call.Should().Be(missing[1].Call);
    }

    [Fact]
    public void SameContractDailyLevelsAndVolatilityAreRequiredForCarryOnly()
    {
        var input = Session(Now);
        var baseline = TrendStops.Build(input, Weekly, [Day, Expiry], Now);
        var wider = input.Future15.Select(x => x.At.Date == Now.Date ? x : x with { High = 25130, Low = 24970 }).ToArray();
        var changed = TrendStops.Build(input with { Future15 = wider }, Weekly, [Day, Expiry], Now);
        changed[0].Should().Be(baseline[0]);
        changed[1].Put.Level.Should().BeLessThan(baseline[1].Put.Level);
        var gap = TrendStops.Build(input with { Future15 = wider.Skip(1).ToArray() }, Weekly, [Day, Expiry], Now);
        gap[1].Put.Code.Should().Be("carry-history");
        gap[1].Put.Basis.Should().Be("spot");
        gap[0].Should().Be(baseline[0]);
    }

    [Fact]
    public void NoLevelPromotionOnStaleExpiredOrConflictingStops()
    {
        var input = Session(Now);
        var conflict = Expiry with { Travel = new(24990, 25200) };
        var stops = TrendStops.Build(input, Weekly, [Day, conflict], Now);
        stops[1].Put.Status.Should().Be("conflict");
        stops[1].Call.Status.Should().Be("confirmed");
        var stale = TrendStops.Build(input, Weekly, [Day], Now.AddSeconds(60)).Single();
        stale.Call.Status.Should().Be("stale");
        stale.Call.Level.Should().Be(stops[0].Call.Level);
        TrendStops.Build(input, Weekly, [Day], Close.AddMinutes(-15)).Single().Call.Status.Should().Be("expired");
        var wrong = TrendStops.Build(input with { StopFuture = "BFO:SENSEX26DECFUT" }, Weekly, [Day], Now).Single();
        wrong.Put.Code.Should().Be("wrong-contract");
        wrong.Put.Basis.Should().Be("spot");
    }

    [Theory]
    [InlineData("W1", "NIFTY50")]
    [InlineData("W2", "SENSEX")]
    [InlineData("M1", "NIFTY50")]
    [InlineData("M2", "SENSEX")]
    [InlineData("M3", "NIFTY50")]
    public void BasisCapsRespectTheMatchingIndexAndAiFailureBlocksPairsOnly(string id, string index)
    {
        var input = Session(Now);
        var slot = Weekly with { Id = id };
        if (index == "SENSEX")
            input = input with
            {
                IndexCode = index, StopFuture = "BFO:SENSEX26DECFUT",
                Books = input.Books.Select(b => b with { Symbol = b.Symbol.Replace("NFO:NIFTY", "BFO:SENSEX") }).ToArray()
            };
        var expiry = Expiry with { Travel = new(24970, 25030) };
        var result = TrendStops.Build(input, slot, [Day, expiry], Now);
        result[1].Put.Level.Should().Be(25020);
        result[1].Call.Level.Should().Be(25080);
        result[1].Symbol.Should().Be(input.StopFuture);
        var screened = IndexAnalysisService.Screen(input, slot, Settings(), null, expiry, null, result[1], Now);
        screened.Put.Spread!.Pair.Should().BeNull();
        screened.Put.Spread.Reason.Should().Contain("Both forecasts");
        screened.Put.Status.Should().Be("confirmed");
    }
}
