using System.IO.Compression;
using System.Text.Json;
using MarketEdge.Api.Models;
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
        TargetRule = ScalpTargetRule.Fixed50, Seed = withHistory ? Enumerable.Repeat(1000m, 40).ToArray() : [],
        Bars = Enumerable.Range(0, 15).Select(i => new MinuteBar(Open.AddMinutes(i), 1000, 1001, 999, 1000)).ToList()
    };
    private static Observation Tick(int seconds, decimal price, params OptionDepth[] quotes) =>
        new(Signal.AddSeconds(seconds), Tick: new(price, Signal.AddSeconds(seconds), null, quotes));

    [Fact]
    public void StopWhileFlatCancelsAnApprovedEntryAndIgnoresFurtherObservations()
    {
        var session = Start();
        session.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
        Assert.NotNull(session.Pending);
        session.Step(new(Signal.AddSeconds(2), StopRequestedAt: Signal.AddSeconds(2)));
        Assert.True(session.Finished);
        Assert.Null(session.Pending);
        var ended = session.Save();
        session.Step(Tick(3, 1000, Book(Signal.AddSeconds(3))));
        session.Step(new(Signal.AddSeconds(4), StopRequestedAt: Signal.AddSeconds(4)));
        Assert.Equal(ended, session.Save());
        Assert.Empty(session.Options);
        Assert.Single(session.Events, e => e.Kind == "summary");
    }

    [Fact]
    public void RestartPreservesTheDayAndSkipsMissedSignalsEvenOnLateData()
    {
        var hours = FeedHours.For("us", Day);
        var session = new ScalpSession
        {
            Day = Day, Market = "us", Open = hours.Open, Close = hours.Close, BarOnly = true,
            QqqLossRate = .004m, Seed = Enumerable.Range(960, 40).Select(i => 500 + (i - 1000) * .02m).ToArray(),
            Points = -.5m, DailySpent = 1280,
            Closed = [new("ema", "CALL", hours.Open.AddMinutes(2), hours.Open.AddMinutes(6), -.5m, "stop")]
        };
        MinuteBar Candle(int i)
        {
            var at = hours.Open.AddMinutes(i);
            return i < 5 ? new(at, 500, 500.02m, 499.98m, 500) :
                i < 10 ? new(at, 500, 500.22m, 499.98m, 500.20m) :
                new(at, 500.20m, 500.42m, 499.70m, 500.40m);
        }
        for (int i = 0; i < 10; i++) session.Step(new(hours.Open.AddMinutes(i + 1), Candle(i)));
        var stop = hours.Open.AddMinutes(10);
        session.Step(new(stop, StopRequestedAt: stop));
        var saved = JsonSerializer.SerializeToNode(session)!.AsObject();
        saved.Remove(nameof(ScalpSession.LockedBeforeStop));
        saved.Remove(nameof(ScalpSession.PullbackRule));
        session = ScalpSession.Read(saved.ToJsonString());
        var restart = hours.Open.AddMinutes(15).AddSeconds(3);
        session.Step(new(restart, Restart: true));
        for (int i = 10; i < 15; i++) Assert.Null(session.Step(new(restart.AddSeconds(1), Candle(i))));
        Assert.DoesNotContain(session.Events, e => e.Kind is "setup" or "review");
        Assert.False(session.DayLocked);
        Assert.False(session.Finished);
        Assert.Null(session.StopRequestedAt);
        Assert.Equal((1, -.5m, 1280, 2m, 2m), (session.Entries, session.Points, session.DailySpent, session.Loss, session.Profit));
        Assert.Equal(ScalpPullbackRule.LegacyTouch, session.PullbackRule);
        for (int i = 15; i < 20; i++) session.Step(new(hours.Open.AddMinutes(i + 1), Candle(i)));
        Assert.NotNull(session.Reviewing);
        Assert.Equal(hours.Open.AddMinutes(20), Assert.Single(session.Events, e => e.Kind == "setup").At);
    }

    [Theory]
    [InlineData("risk")]
    [InlineData("profit")]
    [InlineData("limit")]
    [InlineData("gap")]
    [InlineData("unsettled")]
    [InlineData("locked")]
    [InlineData("square_off")]
    public void RestartNeverBypassesSafetyOrReopensAnUnsettledPosition(string blocker)
    {
        var state = Start();
        if (blocker == "risk") state.Points = -50;
        if (blocker == "profit") state.Points = 100;
        if (blocker == "gap") state.SpotGapWhileOpen = true;
        if (blocker == "locked") state.DayLocked = true;
        if (blocker == "limit")
            for (int i = 0; i < 5; i++)
                state.Closed.Add(new("ema", "PUT", Open.AddMinutes(i), Open.AddMinutes(i + 1), -1, "stop"));
        if (blocker == "unsettled")
        {
            state.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
            state.Step(Tick(2, 1000, Book(Signal.AddSeconds(2))));
            state.Step(Tick(3, 990));
            Assert.Equal(1, state.Unsettled);
        }
        state.Step(new(Signal.AddSeconds(4), StopRequestedAt: Signal.AddSeconds(4)));
        var at = blocker == "square_off" ? state.SquareOff : Signal.AddMinutes(1);
        var before = state.Save();
        Assert.Throws<PortfolioError>(() => state.Step(new(at, Restart: true)));
        Assert.Equal(before, state.Save());
    }

    [Fact]
    public void NiftyStopWaitsForFreshSpotAndTheHeldContractsExecutableBidAcrossRecovery()
    {
        var session = Start();
        session.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
        session.Step(Tick(2, 1000, Book(Signal.AddSeconds(2))));
        session.Step(new(Signal.AddSeconds(4), StopRequestedAt: Signal.AddSeconds(4)));
        session = ScalpSession.Read(session.Save());
        session.Step(Tick(3, 1004, Book(Signal.AddSeconds(3))));
        session.Step(Tick(5, 1005, Book(Signal.AddSeconds(5), 105, Contract with { Strike = 1050 })));
        session.Step(Tick(6, 1006, Book(Signal.AddSeconds(6)) with { BidUnits = 65 }));
        session.Step(Tick(7, 1007, Book(Signal.AddSeconds(3))));
        Assert.NotNull(session.Position);
        Assert.False(session.Finished);
        session.Step(Tick(8, 1008, Book(Signal.AddSeconds(8), 105)));
        Assert.True(session.Finished);
        Assert.Null(session.Position);
        Assert.Equal(("manual_stop", 8m), (Assert.Single(session.Closed).Reason, session.Points));
        Assert.Equal(520m, session.Gross);
        Assert.Equal(50000m + session.Net, session.Cash);
        Assert.Equal(0, session.Unsettled);
        Assert.Contains("Stopped by owner", Assert.Single(session.Events, e => e.Kind == "exit").Message);
        Assert.Contains("Monitoring ended", session.Events[^1].Message);
    }

    [Theory]
    [InlineData(499.5, "manual_stop", .25)]
    [InlineData(498.5, "stop", -1)]
    public void QqqStopIgnoresPreRequestClosesAndKeepsProtectionUntilExit(double low, string reason, double points)
    {
        var hours = FeedHours.For("us", Day);
        var at = hours.Open.AddSeconds(90);
        var session = new ScalpSession
        {
            Day = Day, Market = "us", Open = hours.Open, Close = hours.Close, BarOnly = true,
            QqqLossRate = ScalpSignals.QqqDailyLossRate, QqqProfitRate = ScalpSignals.QqqDailyProfitRate,
            Position = new("ema", "EMA9", 1, hours.Open, 500, 499, 502, false)
        };
        session.Step(new(at, StopRequestedAt: at));
        session.Step(new(at, new(hours.Open, 500, 501, 500, 501), Scan: false));
        Assert.False(session.Finished);
        session.Step(new(hours.Open.AddMinutes(2), new(hours.Open.AddMinutes(1), 501, 501, (decimal)low, 500.25m), Scan: false));
        Assert.Equal((reason, (decimal)points), (Assert.Single(session.Closed).Reason, session.Points));
        Assert.True(session.Finished);
        Assert.Null(session.Cash);
        Assert.DoesNotContain(session.Events, e => e.Kind is "review" or "setup");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void FiftyPointsClosesTheTradeButOnlyOneHundredLocksTheDay(int direction)
    {
        var stop = 1000 - 15 * direction;
        var signal = new ScalpSignal("breakout", "test", direction, 1000 - 10 * direction, stop, "{}");
        var state = Start();
        state.Respond(signal, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state.Step(Tick(2, 1000));
        Assert.Equal(stop, state.Position!.Stop);
        var target = 1000 + 50 * direction;
        Assert.Equal(target, state.Position.Target);
        state.Step(Tick(3, target));
        var near = 1000 + 49 * direction;
        state.Step(new(Signal.AddMinutes(1), new(Signal, 1000, Math.Max(1000, near), Math.Min(1000, near), near), Scan: false));
        Assert.NotNull(state.Position);
        state = ScalpSession.Read(state.Save());
        state.Step(new(Signal.AddMinutes(2), new(Signal.AddMinutes(1), near, Math.Max(near, target),
            Math.Min(near, target), target), Scan: false));
        Assert.Equal(("target", 50m), (Assert.Single(state.Closed).Reason, state.Points));
        Assert.False(state.DayLocked);

        state.Respond(signal, Signal.AddMinutes(2), Signal.AddSeconds(121), true, "APPROVE");
        state.Step(Tick(122, 1000));
        state.Step(Tick(123, target));
        Assert.Equal(("daily_profit", 100m), (state.Closed[1].Reason, state.Points));
        Assert.True(state.DayLocked);
    }

    [Fact]
    public void WideEmaKeepsTheOriginalStopAndUsesFiftyPointsFromTheFill()
    {
        var state = Start();
        var signal = Buy with { Mean = 952.6m, Stop = 950.6m };
        state.Respond(signal, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state = ScalpSession.Read(state.Save());
        state.Step(Tick(2, 1002));
        Assert.Equal(1052m, state.Position!.Target);
        Assert.Equal(950.6m, state.Position.Stop);
        state.Step(Tick(3, 952));
        Assert.Equal(("daily_loss", -50m), (Assert.Single(state.Closed).Reason, state.Points));
    }

    [Fact]
    public void RecordedFloorPolicyKeepsTwoRAboveSixtyAndTheOriginalDailyLimit()
    {
        var checkpoint = JsonSerializer.SerializeToNode(Start())!.AsObject();
        checkpoint.Remove(nameof(ScalpSession.TargetRule));
        checkpoint[nameof(ScalpSession.MinimumTarget)] = 60m;
        var state = ScalpSession.Read(checkpoint.ToJsonString());
        state.Respond(Buy with { Stop = 950.6m }, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state.Step(Tick(2, 1000));
        Assert.Equal(1098.8m, state.Position!.Target);
        Assert.Equal(950.6m, state.Position.Stop);
        state.Step(Tick(3, 1100));
        Assert.Equal("daily_profit", Assert.Single(state.Closed).Reason);
        Assert.True(state.DayLocked);
    }

    [Theory]
    [InlineData(1, "CE (CALL)", "25,650.00 (25.00 pts below)", "25,725.00 (50.00 pts above)")]
    [InlineData(-1, "PE (PUT)", "25,700.00 (25.00 pts above)", "25,625.00 (50.00 pts below)")]
    public void TelegramUsesTheFilledStrikeAndOriginalSpotLevelsEvenAfterAtmMoves(
        int direction, string option, string stop, string target)
    {
        var session = Start();
        var signal = Buy with { Direction = direction, Mean = 25675 - 23 * direction, Stop = 25675 - 25 * direction };
        session.Respond(signal, Signal, Signal.AddSeconds(1), true, "APPROVE");
        var contract = Contract with { Strike = 25700, Right = option[..2], Expiry = Day.AddDays(4) };
        var entry = Signal.AddSeconds(2);
        session.Step(Tick(2, 25675, Book(entry, 139.40m, contract with { Strike = 25650 }), Book(entry, 139.40m, contract)));
        session = ScalpSession.Read(session.Save());
        var exit = Signal.AddSeconds(3);
        var newAtm = contract with { Strike = 25700 + 100 * direction };
        session.Step(Tick(3, 25675 + 100 * direction, Book(exit, 90, newAtm), Book(exit, 207.40m, contract)));

        foreach (var (kind, action) in new[] { ("entry", "BUY"), ("exit", "SELL") })
        {
            var e = Assert.Single(session.Events, e => e.Kind == kind);
            var message = TelegramMessageFormatting.Render(ScalpTelegram.Format(e, session.Market, false, null));
            var heading = $"{action} NIFTY 25700 {option}";
            Assert.Contains(message.Entities, entity => message.Text.Substring(entity.Offset, entity.Length) == heading);
            Assert.Contains("Expiry: 22 Dec 2026\nQty: 130 units (2 lots)", message.Text);
            Assert.Contains($"NIFTY entry: 25,675.00\nSL: {stop}\nTarget: {target}", message.Text);
            Assert.Contains("INR 140.40", message.Text);
            Assert.DoesNotContain("**", message.Text);
            if (kind == "entry") Assert.DoesNotContain("207.40", message.Text);
            else
            {
                Assert.Contains("Exit premium (bid): INR 207.40", message.Text);
                Assert.Contains("Premium change: +67.00 pts", message.Text);
                Assert.Contains("Reason: Daily profit limit (touch)", message.Text);
                Assert.Contains("Trade: +100.00 pts", message.Text);
            }
        }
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
            Assert.All(state.Events.Where(e => e.Kind is "entry" or "exit"), e =>
            {
                Assert.Contains("Points only", e.Message);
                Assert.DoesNotContain("BUY NIFTY", e.Message);
                Assert.DoesNotContain("SELL NIFTY", e.Message);
            });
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
        var pendingExit = Assert.Single(funded.Events, e => e.Kind == "exit").Message;
        Assert.Contains("SELL NIFTY 1000 CE (CALL)", pendingExit);
        Assert.Contains("Exit premium unavailable", pendingExit);
        Assert.DoesNotContain("Gross:", pendingExit);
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
    public void SpotOutageCancelsAnApprovalAndWaitsForAFreshTickBeforeRecovering()
    {
        var state = Start();
        state.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
        var interruption = new Observation(Signal.AddSeconds(4), Alert: ScalpSession.StaleSpot, SpotInterrupted: true);
        state.Step(interruption);
        state.Step(interruption);
        Assert.Single(state.Events, e => e.Kind == "alert");
        Assert.Null(state.Pending);
        state.Step(Tick(2, 1000) with { At = Signal.AddSeconds(6) });
        Assert.True(state.Interrupted);
        state.Step(Tick(7, 1000));
        state.Step(Tick(8, 1000));
        Assert.False(state.Interrupted);
        Assert.False(state.DayLocked);
        Assert.Null(state.Position);
        Assert.Single(state.Events, e => e.Kind == "recovery");
    }

    [Fact]
    public void FirstFreshTickProtectsTheOpenTradeWithoutUnlockingNewEntries()
    {
        var state = Start();
        state.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
        state.Step(Tick(2, 1000, Book(Signal.AddSeconds(2))));
        state.Step(new(Signal.AddSeconds(6), Alert: ScalpSession.StaleSpot, SpotInterrupted: true));
        Assert.True(state.Interrupted);
        Assert.True(state.DayLocked);
        state = ScalpSession.Read(state.Save());
        state.Step(Tick(16, 988, Book(Signal.AddSeconds(16), 91)));
        Assert.Equal(("stop", -12m), (Assert.Single(state.Closed).Reason, state.Points));
        Assert.Equal(91m, Assert.Single(state.Options).ExitPrice);
        Assert.True(state.DayLocked);
        Assert.False(state.Interrupted);
        Assert.Null(state.LastAlert);
        var recovered = Assert.Single(state.Events, e => e.Kind == "recovery");
        Assert.Contains("entries remain locked", ScalpTelegram.Format(recovered, state.Market, false, null));
        state.Respond(Buy, Signal.AddSeconds(17), Signal.AddSeconds(18), true, "APPROVE");
        Assert.Null(state.Pending);
        state.Finish(state.SquareOff);
        Assert.Contains("gap during an open trade", state.Events[^1].Message);
    }

    [Fact]
    public void LegacyReplayRestoresTimelineOnlyGapBeforeTheNextTickWithoutEditingTheRecording()
    {
        var capture = Start();
        capture.Alert(Signal.AddSeconds(5), "NIFTY spot stream gap or stale observation.");
        capture.Alert(Signal.AddSeconds(15), "Spot monitoring interrupted; verify the open trade before new entries.");
        using var stream = new MemoryStream();
        using (var zip = new BrotliStream(stream, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(zip, new[] { Tick(2, 1000), Tick(16, 988) });
        var original = new ScalpTape(Guid.NewGuid(), 0, stream.ToArray());
        var copy = Assert.Single(PortfolioService.CopyScalpTape(Guid.NewGuid(), capture, [original]));
        Assert.Equal(stream.ToArray(), original.Payload);
        using var reader = new BrotliStream(new MemoryStream(copy.Payload), CompressionMode.Decompress);
        var replay = Start();
        replay.Respond(Buy, Signal, Signal.AddSeconds(1), true, "APPROVE");
        foreach (var observation in JsonSerializer.Deserialize<Observation[]>(reader)!)
            replay.Step(observation);
        Assert.Equal(new[] { "review", "entry", "alert", "alert", "recovery", "exit" }, replay.Events.Select(e => e.Kind));
        Assert.Equal(capture.Events.Select(e => e.At), replay.Events.Where(e => e.Kind == "alert").Select(e => e.At));
        Assert.True(replay.DayLocked);
        Assert.False(replay.Interrupted);
    }

    [Fact]
    public void SummarySeparatesRejectionsFromFailedExpiredAndBlockedReviews()
    {
        var state = Start();
        state.Respond(Buy, Signal, Signal.AddSeconds(1), false, "REJECT");
        state.Respond(Buy, Signal, Signal.AddSeconds(2), false, "HTTP 503", failure: "failed");
        state.Respond(Buy, Signal, Signal.AddSeconds(31), true, "APPROVE");
        state.Respond(Buy, Signal, Signal.AddSeconds(32), false, "Budget exhausted", null, "blocked");
        state.Finish(state.SquareOff);
        var posted = Assert.Single(state.Events, e => e.Kind == "review" && e.Message != null);
        Assert.Equal("failed", posted.Decision);
        var summary = Assert.Single(state.Events, e => e.Kind == "summary");
        Assert.Contains("0 approved, 1 rejected, 1 failed, 1 expired, 1 blocked", summary.Detail);
        Assert.Contains("0 approved, 1 rejected, 1 failed, 1 expired, 1 blocked", summary.Message);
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
    public void QqqTradeStopLeavesRoomForAnotherEntryBeforeTheDailyLimitLocks()
    {
        var hours = FeedHours.For("us", Day);
        var session = new ScalpSession
        {
            Day = Day, Market = "us", Open = hours.Open, Close = hours.Close, BarOnly = true,
            QqqLossRate = ScalpSignals.QqqDailyLossRate, QqqProfitRate = ScalpSignals.QqqDailyProfitRate,
            Bars = [new(hours.Open, 664.88m, 667.50m, 664.80m, 667.33m)],
            Position = new("ema", "EMA9", 1, hours.Open, 667.33m, 665.83m, 670.33m, false)
        };
        var checkpoint = JsonSerializer.SerializeToNode(session)!.AsObject();
        checkpoint.Remove(nameof(ScalpSession.QqqLossRate));
        checkpoint.Remove(nameof(ScalpSession.QqqProfitRate));
        var legacy = ScalpSession.Read(checkpoint.ToJsonString());
        var first = new Observation(hours.Open.AddMinutes(2),
            new(hours.Open.AddMinutes(1), 667.33m, 667.50m, 665.80m, 666m));
        legacy.Step(first);
        Assert.Equal(("daily_loss", -1.33m, true), (Assert.Single(legacy.Closed).Reason, legacy.Points, legacy.DayLocked));

        session.Step(first);
        Assert.Equal(("stop", -1.50m, false), (Assert.Single(session.Closed).Reason, session.Points, session.DayLocked));
        session = ScalpSession.Read(session.Save());
        Assert.Equal((1.99m, 5.98m), (session.Loss, session.Profit));
        var at = first.At;
        session.Respond(new("ema", "EMA21", -1, 667.95m, 668m, "{}"), at, at.AddSeconds(5), true, "APPROVE");
        session.Step(new(at.AddMinutes(1), new(at, 666m, 666.10m, 665.80m, 666m)));
        session.Step(new(at.AddMinutes(2), new(at.AddMinutes(1), 666m, 667.16m, 665.90m, 667m)));
        Assert.Equal(("daily_loss", -.49m), (session.Closed[1].Reason, session.Closed[1].Points));
        Assert.True(session.DayLocked);
        Assert.Equal(-1.99m, session.Points);
    }

    [Fact]
    public void QqqProfitLockUsesOpeningPriceAndRealizedPointsWithoutChangingTwoR()
    {
        var hours = FeedHours.For("us", Day);
        var session = new ScalpSession
        {
            Day = Day, Market = "us", Open = hours.Open, Close = hours.Close, BarOnly = true,
            QqqLossRate = ScalpSignals.QqqDailyLossRate, QqqProfitRate = ScalpSignals.QqqDailyProfitRate,
            Bars = [new(hours.Open, 665m, 666m, 665m, 666m)], Points = 1m,
            Closed = [new("breakout", "CALL", hours.Open, hours.Open.AddMinutes(1), 1m, "target")]
        };
        var at = hours.Open.AddMinutes(1);
        session.Respond(new("ema", "EMA9", 1, 663.05m, 663m, "{}"), at, at, true, "APPROVE");
        session.Step(new(at.AddMinutes(1), new(at, 666, 666, 666, 666)));
        session.Step(new(at.AddMinutes(2), new(at.AddMinutes(1), 666, 669, 666, 668)));
        session = ScalpSession.Read(session.Save());
        Assert.Equal((2m, 5.99m), (session.Loss, session.Profit));
        Assert.Equal(672m, session.Position!.Target);
        session.Step(new(at.AddMinutes(3), new(at.AddMinutes(2), 668, 670.99m, 667, 668)));
        Assert.Equal(("daily_profit", 4.99m), (session.Closed[^1].Reason, session.Closed[^1].Points));
        Assert.Equal(5.99m, session.Points);
        Assert.True(session.DayLocked);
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
        var message = ScalpTelegram.Format(session.Events[^1], session.Market, session.BarOnly, null);
        Assert.Contains("QQQ | EXIT PUT", message);
        Assert.Contains("QQQ exit: 500.50", message);
        Assert.DoesNotContain("INR", message);
        Assert.DoesNotContain("NIFTY", message);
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
        Assert.True(PortfolioService.ParseSignoff(answer, "NSE-R1", 1).Approved);
        var floor = answer.Replace("NSE-R1", "NSE-R2");
        Assert.True(PortfolioService.ParseSignoff(floor, "NSE-R2", 1).Approved);
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(floor, "NSE-R4", 1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer, "QQQ-R1", 1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer, "NSE-R1", -1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer.Replace("99", "101"), "NSE-R1", 1));
        Assert.Throws<JsonException>(() => PortfolioService.ParseSignoff(answer.Replace("{", "{\"lots\":5,"), "NSE-R1", 1));
    }
}
