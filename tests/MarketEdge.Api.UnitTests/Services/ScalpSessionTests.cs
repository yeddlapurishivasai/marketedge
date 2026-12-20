using System.Text.Json;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class ScalpSessionTests
{
    private static readonly DateOnly Day = new(2026, 12, 18);
    private static readonly DateTimeOffset Open = FeedHours.For("india", Day).Open;
    private static readonly DateTimeOffset Signal = Open.AddMinutes(15);
    private static readonly ScalpSignal Buy = new("ema", "EMA9", 1, 992, 990, "{}");
    private static readonly OptionContract Contract = new("sahi", "NIFTY_TEST", "42", Day, 1000, "CE", 65, .05m);
    private static OptionDepth Book(DateTimeOffset at, decimal bid = 100, OptionContract? contract = null) =>
        new(contract ?? Contract, bid, 130, bid + 1, 130, at, at);
    private static ScalpSession Start(decimal cash = 50000, bool withHistory = true) => new()
    {
        Day = Day, Market = "india", Open = Open, Close = Open.AddMinutes(375), Lots = 2, Cash = cash,
        MinimumTarget = ScalpSignals.NiftyMinimumTarget, Seed = withHistory ? Enumerable.Repeat(1000m, 40).ToArray() : [],
        Bars = Enumerable.Range(0, 15).Select(i => new MinuteBar(Open.AddMinutes(i), 1000, 1001, 999, 1000)).ToList()
    };
    private static Observation Tick(int seconds, decimal price, params OptionDepth[] quotes) =>
        new(Signal.AddSeconds(seconds), Tick: new(price, Signal.AddSeconds(seconds), null, quotes));

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void NiftyKeepsTheOriginalStopAndWaitsForTheSixtyPointClose(int direction)
    {
        var stop = 1000 - 25 * direction;
        var signal = new ScalpSignal("breakout", "test", direction, 1000 - 10 * direction, stop, "{}");
        var state = Start();
        state.Respond(signal, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state.Step(Tick(2, 1000));
        Assert.Equal(stop, state.Position!.Stop);
        Assert.Equal(1000 + 60 * direction, state.Position.Target);
        Assert.Equal(1000 + 50 * direction, signal.TargetFrom(1000, 0));
        var near = 1000 + 50 * direction;
        state.Step(new(Signal.AddMinutes(1), new(Signal, 1000, Math.Max(1000, near), Math.Min(1000, near), near), Scan: false));
        Assert.NotNull(state.Position);
        state = ScalpSession.Read(state.Save());
        var target = 1000 + 60 * direction;
        state.Step(new(Signal.AddMinutes(2), new(Signal.AddMinutes(1), near, Math.Max(near, target),
            Math.Min(near, target), target), Scan: false));
        Assert.Equal(("target", 60m), (Assert.Single(state.Closed).Reason, state.Points));
    }

    [Fact]
    public void WiderEmaTargetsRemainTwiceTheRiskAndDailyProfitStillLocksOnTouch()
    {
        var state = Start();
        var signal = Buy with { Stop = 950.6m };
        state.Respond(signal, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state.Step(Tick(2, 1000));
        Assert.Equal(1098.8m, state.Position!.Target);
        Assert.Equal(950.6m, state.Position.Stop);
        state.Step(Tick(3, 1100));
        Assert.Equal("daily_profit", Assert.Single(state.Closed).Reason);
        Assert.True(state.DayLocked);
    }

    [Fact]
    public void ExactReplayAndRecoveredSessionHaveTheSameFundedTradeAndPointPath()
    {
        var entry = Signal.AddSeconds(12);
        var exit = Signal.AddSeconds(14);
        var events = new[] { Tick(5, 1001), Tick(12, 1002, Book(entry.AddSeconds(-3))),
            Tick(13, 1000), Tick(14, 988, Book(exit, 90), Book(exit, 125, Contract with { Strike = 950 })) };
        ScalpSession Run(bool recover)
        {
            var session = Start();
            session.Respond(Buy, Signal, Signal.AddSeconds(10), true, "APPROVE");
            foreach (var e in events)
            {
                session.Step(e);
                if (recover) session = ScalpSession.Read(session.Save());
            }
            return session;
        }
        var result = Run(true);
        Assert.Equal(Run(false).Events, result.Events);
        Assert.Equal(-14, result.Points);
        var trade = Assert.Single(result.Closed);
        Assert.Equal(entry, trade.EntryTime);
        var option = Assert.Single(result.Options);
        Assert.Equal(Contract, option.Sell!.Contract);
        Assert.Equal(-1430m, result.Gross);
        Assert.True(result.Net < result.Gross);
        Assert.Equal(50000 + result.Net, result.Cash);
        Assert.Equal(0, result.Unsettled);
        Assert.False(option.Settle(exit, [Book(exit)]));
    }

    [Fact]
    public void MissingQuotesOrFundingDoNotChangeSignalsOrCreatePhantomCash()
    {
        foreach (var (cash, age) in new[] { (1, 0), (50000, 4) })
        {
            var state = Start(cash);
            state.Respond(Buy, Signal, Signal.AddSeconds(10), true, "APPROVE");
            state.Step(Tick(11, 1000, Book(Signal.AddSeconds(11 - age))));
            state.Step(Tick(15, 990, Book(Signal.AddSeconds(15))));
            Assert.Equal(-10, state.Points);
            Assert.Equal(cash, state.Cash);
            Assert.Empty(state.Options);
            Assert.Null(state.Gross);
        }
        var funded = Start();
        funded.Respond(Buy, Signal, Signal.AddSeconds(10), true, "APPROVE");
        funded.Step(Tick(11, 1000, Book(Signal.AddSeconds(11))));
        var remaining = funded.Cash;
        funded.Step(Tick(12, 990, Book(Signal.AddSeconds(12), 88, Contract with { Strike = 950 })));
        Assert.Equal(1, funded.Unsettled);
        Assert.Null(funded.Gross);
        Assert.Equal(remaining, funded.Cash);
        Assert.True(remaining < 50000);
        funded.Step(Tick(13, 989, Book(Signal.AddSeconds(13), 81)));
        Assert.Equal(remaining, funded.Cash);
        funded.Step(Tick(14, 988, Book(Signal.AddSeconds(12), 91)));
        Assert.Equal(0, funded.Unsettled);
        Assert.Equal(50000 + funded.Net, funded.Cash);
        Assert.Single(funded.Events, e => e.Kind == "reconciled");
        Assert.Single(funded.Events, e => e.Kind == "exit");
    }

    [Fact]
    public void PutBooksLongPremiumOnTheHigherAtmTieAndKeepsSameDayExpiry()
    {
        var now = Signal.AddSeconds(3);
        var put = Contract with { Right = "PE", Strike = 1050, Symbol = "TEST_PE" };
        var leg = PaperOption.Enter(Day, now, 1025, "PUT", 1, 10000,
            [Book(now, 66, put with { Strike = 1000 }), Book(now, 66, put with { Expiry = Day.AddDays(7) }),
             Book(now, 66, put)]).Leg;
        Assert.NotNull(leg);
        Assert.Equal(put, leg.Contract);
        Assert.True(leg.Settle(now.AddSeconds(2), [Book(now.AddSeconds(2), 77, put)]));
        Assert.Equal(650m, leg.Gross);
        Assert.Equal(10m, leg.EntryFees!.Brokerage);
        Assert.Equal(8m, leg.ExitFees!.Stt);
    }

    [Fact]
    public void HistoricalPremiumUsesOnlyTheLockedContractAndExactTradedExitMinute()
    {
        var at = Signal.AddMinutes(1);
        var exit = at.AddMinutes(27);
        var option = Contract with { Right = "PE", Expiry = Day.AddDays(4) };
        var entry = new OptionMinute(option, new(at, 110, 115, 95, 104) { Volume = 130 });
        var price = new OptionMinute(option, new(exit.AddMinutes(-1), 80, 127, 79, 120) { Volume = 130 });
        var leg = PaperOption.EnterHistorical(Day, at, "PUT", 2, 20000, entry, null).Leg;
        Assert.NotNull(leg);
        Assert.False(leg.Settle(exit, [], price with { Contract = option with { Strike = 1050 } }));
        Assert.False(leg.Settle(exit, [], price with { Bar = price.Bar with { Start = exit } }));
        Assert.False(leg.Settle(exit, [], price with { Bar = price.Bar with { Volume = 0 } }));
        Assert.Null(leg.Gross);
        Assert.Null(leg.Credit);
        Assert.True(leg.Settle(exit, [], price));
        Assert.Equal(1300, leg.Gross);
        Assert.Equal(leg.Credit - leg.Debit, leg.Net);
        Assert.Equal("1m close", leg.Evidence(true).Basis);
        Assert.Null(leg.Evidence(false).Exit);
        Assert.Null(leg.Sell);

        var gap = PaperOption.EnterHistorical(Day, at, "PUT", 1, 20000, entry, null).Leg;
        Assert.NotNull(gap);
        Assert.True(gap.Settle(exit, [], price, gap: true));
        Assert.Equal(-1950, gap.Gross);
        Assert.Equal("1m open", gap.Evidence(true).Basis);
        Assert.Null(PaperOption.EnterHistorical(Day, at, "PUT", 3, 50000, entry, null).Leg);
        Assert.Null(PaperOption.EnterHistorical(Day, at, "PUT", 2, 14299, entry, null).Leg);
    }

    [Fact]
    public void ApprovalDeadlineAndDailyLimitsAreIndependentOfExitMonitoring()
    {
        var session = Start();
        session.Respond(Buy, Signal, Signal.AddMilliseconds(30001), true, "late");
        session.Step(Tick(31, 1000));
        Assert.Equal(0, session.Entries);
        session = Start();
        session.Points = -45;
        session.Respond(Buy, Signal, Signal.AddSeconds(30), true, "APPROVE");
        session.Step(Tick(30, 1000));
        session.Step(Tick(31, 983) with { Scan = false });
        Assert.Equal(-62, session.Points);
        Assert.True(session.DayLocked);
        Assert.Equal("daily_loss", Assert.Single(session.Closed).Reason);
    }

    [Fact]
    public void AScanWithoutVerifiedIndicatorHistoryCannotBeReportedAsNoSetups()
    {
        var state = Start(withHistory: false);
        var error = Assert.Throws<PortfolioError>(() =>
            state.Step(new(Signal.AddMinutes(1), new(Signal, 1000, 1001, 999, 1000))));
        Assert.Contains("EMA history", error.Message);
        Assert.False(state.Finished);
    }

    [Fact]
    public void QqqUsesTheNextFullMinuteAndEvaluatesThatBarsAmbiguousTouchStopFirst()
    {
        var hours = FeedHours.For("us", Day);
        var at = hours.Open.AddMinutes(15);
        var session = new ScalpSession
        {
            Day = Day, Market = "us", Open = hours.Open, Close = hours.Close, BarOnly = true,
            Seed = Enumerable.Repeat(500m, 78).ToArray(),
            Bars = Enumerable.Range(0, 15).Select(i => new MinuteBar(hours.Open.AddMinutes(i), 500, 500, 500, 500)).ToList()
        };
        session.Respond(new("ema", "EMA21", -1, 500.46m, 500.5m, "{}"), at, at.AddSeconds(12), true, "APPROVE");
        session.Step(new(at.AddMinutes(1), new(at, 500.1m, 500.2m, 499.9m, 500)));
        Assert.Null(session.Position);
        session.Step(new(at.AddMinutes(2), new(at.AddMinutes(1), 500, 501, 497, 499)));
        Assert.Equal(at.AddMinutes(1), Assert.Single(session.Closed).EntryTime);
        Assert.Equal(at.AddMinutes(2), Assert.Single(session.Events, e => e.Kind == "entry").ObservedAt);
        Assert.Equal(-.50m, session.Points);
        Assert.Contains("ambiguous", session.Events[^1].Detail);
        Assert.Null(session.Cash);
        Assert.Equal((1m, 2m), (session.Loss, session.Profit));
    }

    [Fact]
    public void SignoffIsStrictEvenIfConfidenceIsHigh()
    {
        const string answer = """
            {"policy":"NSE-R1","decision":"APPROVE","side":"CALL","confidence":99,
             "market_condition":"TRENDING","entry_quality":"FAIR","stop_quality":"VALID","reason":"Clean rejection."}
            """;
        Assert.True(PortfolioService.ParseSignoff(answer, "india", 1).Approved);
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer, "india", 1, 60));
        Assert.True(PortfolioService.ParseSignoff(answer.Replace("NSE-R1", "NSE-R2"), "india", 1, 60).Approved);
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer, "us", 1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer, "india", -1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer.Replace("99", "101"), "india", 1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer.Replace("{", "{\"lots\":5,"), "india", 1));
    }
}
