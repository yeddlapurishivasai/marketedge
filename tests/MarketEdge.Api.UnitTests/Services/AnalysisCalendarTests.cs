using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class AnalysisCalendarTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);
    private static readonly DateTimeOffset Now = new(Today.ToDateTime(new(10, 0)), KiteRead.Ist);

    private static Dictionary<DateOnly, OptionsExchangeSession> Calendar() =>
        Enumerable.Range(0, 120).Select(Today.AddDays).ToDictionary(d => d, d => new OptionsExchangeSession
        {
            SessionDate = d,
            IsTradingDay = d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
            OpenTime = new(9, 15), CloseTime = new(15, 30)
        });

    private static AnalysisCalendar Resolve(DateTimeOffset now, Dictionary<DateOnly, OptionsExchangeSession> sessions,
        params (DateOnly Date, bool Monthly)[] listings)
    {
        var active = listings.Where(x => AnalysisCalendar.Active(x.Date, now, sessions.GetValueOrDefault(x.Date)))
            .Select((x, i) => new Contract($"C{i}", (uint)i + 1, x.Date, 20000, true, x.Monthly)).ToList();
        SelectExpiries(active, DateOnly.FromDateTime(now.Date), [], out var dates);
        return AnalysisCalendar.Resolve(now, sessions, dates);
    }

    [Fact]
    public void RollsAtActualCloseAndKeepsDistinctWeeklyMonthlyPoliciesAcrossYearEnd()
    {
        var sessions = Calendar();
        sessions[Today].CloseTime = new(12, 45);
        var december = Today.AddDays(7);
        var january = new DateOnly(2027, 1, 26);
        var february = new DateOnly(2027, 2, 23);
        AnalysisCalendar Run(DateTimeOffset at) => Resolve(at, sessions, (Today, false), (december, true),
            (Today.AddDays(14), false), (january, true), (february, true));
        var close = Now.AddHours(2).AddMinutes(45);
        var before = Run(close.AddSeconds(-1));
        before.Slots.Select(s => (s.Id, s.FundamentalPct)).Should().Equal(("W1", 5), ("W2", 10),
            ("M1", 20), ("M2", 35), ("M3", 50));
        before.Slots.Select(s => s.Expiry).Should().Equal(Today, december, december, january, february);
        before.Slots[1].Overlap.Should().Be("M1");
        before.Slots[2].Overlap.Should().Be("W2");
        before.Slots[0].TargetAt.Should().Be(close).And.Be(before.DayTarget);
        before.Slots[0].Sessions.Should().Be(1);
        before.DayLabel.Should().Be("Today");

        var after = Run(close);
        after.DayLabel.Should().Be("Next session");
        after.DayTarget.Should().Be(Now.AddDays(1).AddHours(5.5));
        after.Slots[0].Expiry.Should().Be(december);
        after.Slots[0].Overlap.Should().Be("M1");
        after.Slots[0].Sessions.Should().Be(5);
        after.Slots[1].Expiry.Should().Be(Today.AddDays(14));
        var rolled = Run(Now.AddDays(7).AddHours(6));
        rolled.Slots[2].Expiry.Should().Be(january);
        rolled.Slots[3].Expiry.Should().Be(february);
        rolled.Slots[4].Expiry.Should().BeNull();
    }

    [Fact]
    public void PreOpenHolidayAndSpecialWeekendUsePublishedHoursWithoutInventingWeekTwoOrAMissingMonth()
    {
        var sessions = Calendar();
        var friday = Today.AddDays(3);
        var saturday = friday.AddDays(1);
        sessions[friday].IsTradingDay = false;
        sessions[saturday].IsTradingDay = true;
        sessions[saturday].OpenTime = new(17, 30);
        sessions[saturday].CloseTime = new(18, 30);
        var jan = new DateOnly(2027, 1, 25);
        var mar = new DateOnly(2027, 3, 30);
        AnalysisCalendar Run(DateTimeOffset now) => Resolve(now, sessions, (friday, false), (saturday, true),
            (jan, true), (mar, true));
        var holiday = Run(Now.AddDays(3));
        holiday.DayTarget.Should().Be(Now.AddDays(4).AddHours(8.5));
        holiday.DayTarget!.Value.Offset.Should().Be(KiteRead.Ist);
        holiday.DayLabel.Should().Be("Next session");
        holiday.Slots[0].TargetAt.Should().Be(holiday.DayTarget);
        holiday.Slots[1].Expiry.Should().BeNull();
        holiday.Slots[3].Expiry.Should().Be(jan);
        holiday.Slots[4].Expiry.Should().BeNull();
        holiday.Slots[4].UnavailableReason.Should().NotBeEmpty();
        var preOpen = Run(Now.AddDays(4));
        preOpen.DayLabel.Should().Be("Today");
        preOpen.DayTarget.Should().Be(holiday.DayTarget);
        AnalysisCalendar.LastClose(Now.AddDays(4), sessions).Should().Be(Now.AddDays(2).AddHours(5.5));
    }

    [Fact]
    public void GapsAndUnverifiedCloseNeverBecomeTargetsOrInferredSessionCounts()
    {
        var sessions = Calendar();
        sessions.Remove(Today.AddDays(1));
        var result = Resolve(Now, sessions, (Today, false), (Today.AddDays(7), true));
        result.Slots[0].Expiry.Should().Be(Today);
        result.Slots[1].Sessions.Should().BeNull();
        result.Slots[1].UnavailableReason.Should().Contain("calendar");
        Resolve(Now.AddHours(6), sessions, (Today.AddDays(7), true)).DayTarget.Should().BeNull();
        sessions[Today].CloseTime = null;
        var invalid = Resolve(Now, sessions, (Today, false));
        invalid.DayTarget.Should().BeNull();
        invalid.Slots.Should().OnlyContain(s => s.TargetAt == null && s.UnavailableReason != null);
    }
}
