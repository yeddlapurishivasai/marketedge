using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Services.Scalping;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class ScalpSignalTests
{
    private static readonly DateTimeOffset Open = new(2026, 6, 15, 3, 45, 0, TimeSpan.Zero);
    private static readonly decimal[] FlatSeed = Enumerable.Repeat(1000m, 40).ToArray();
    private static readonly decimal[] RisingSeed = Enumerable.Range(960, 40).Select(i => (decimal)i).ToArray();
    private const ScalpPullbackRule Legacy = ScalpPullbackRule.LegacyTouch;

    private static MinuteBar Bar(int i, decimal o = 1000, decimal h = 1001, decimal l = 999, decimal c = 1000) =>
        new(Open.AddMinutes(i), o, h, l, c);
    private static MinuteBar[] Flat(int n) => Enumerable.Range(0, n).Select(i => Bar(i)).ToArray();
    private static MinuteBar Mirror(MinuteBar b) =>
        new(b.Start, 2000 - b.Open, 2000 - b.Low, 2000 - b.High, 2000 - b.Close);
    private static decimal Qqq(decimal price) => 500 + (price - 1000) * 0.02m;
    private static MinuteBar[] QqqBars(MinuteBar[] bars, DateTimeOffset open) =>
        bars.Select((b, i) => new MinuteBar(open.AddMinutes(i).ToOffset(TimeSpan.FromHours(3)),
            Qqq(b.Open), Qqq(b.High), Qqq(b.Low), Qqq(b.Close))).ToArray();
    private static MinuteBar[] Pullback(int n = 15) => Enumerable.Range(0, n).Select(i => i < n - 10
        ? Bar(i) : i < n - 5 ? Bar(i, 1000, 1011, 999, 1010) : Bar(i, 1010, 1021, 985, 1020)).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void LegacyNiftyNearTouchesAreInclusiveDirectionalAndDoNotMoveStops(int direction)
    {
        MinuteBar[] Bars(decimal low, bool slow = false) => Enumerable.Range(0, 15).Select(i =>
        {
            var b = i < 5 ? Bar(i) : i < 10 ? Bar(i, 1000, 1012, 999, slow ? 1011 : 1010)
                : Bar(i, 1010, slow ? 1024 : 1021, low, slow ? 1023 : 1020);
            return direction == 1 ? b : Mirror(b);
        }).ToArray();

        var near = Bars(1008.60m);
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", FlatSeed, near, [], pullbackRule: Legacy));
        Assert.Equal(("EMA9 (near 3.00 pts)", direction), (hit.Setup, hit.Direction));
        Assert.Equal(hit.Mean - 2 * direction, hit.Stop);
        Assert.Contains(hit.Setup, hit.Snapshot);
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, near, emaBuffer: 0, pullbackRule: Legacy));
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, Bars(1008.61m), pullbackRule: Legacy));
        Assert.Equal("EMA9+EMA21 (near 3.00 pts)+VWAP",
            ScalpSignals.Detect("india", FlatSeed, Bars(1006m, true), pullbackRule: Legacy)?.Setup);
        Assert.Equal("EMA9+VWAP", ScalpSignals.Detect("india", FlatSeed, Bars(1006.01m, true), pullbackRule: Legacy)?.Setup);
        var usOpen = new DateTimeOffset(2026, 6, 15, 13, 30, 0, TimeSpan.Zero);
        Assert.Null(ScalpSignals.Detect("us", FlatSeed.Select(Qqq).ToArray(), QqqBars(near, usOpen), pullbackRule: Legacy));
    }

    private static MinuteBar[] Excursion(decimal low = 1006, decimal away = 1012.5m, decimal departureLow = 1006) =>
        Enumerable.Range(0, 30).Select(i => i switch
        {
            < 5 => Bar(i),
            < 10 => Bar(i, 1010, 1014, departureLow, away),
            < 15 => Bar(i, 1020, 1021, low, 1020),
            < 20 => Bar(i, 1020, 1021, 1008, 1020),
            < 25 => Bar(i, 1035, 1041, 1033, 1040),
            _ => Bar(i, 1040, 1041, 1020, 1040)
        }).ToArray();

    [Theory]
    [InlineData("india", 1)]
    [InlineData("india", -1)]
    [InlineData("us", 1)]
    [InlineData("us", -1)]
    public void FirstReturnNeedsCleanDisplacementConsumesTouchesAndRearms(string market, int direction)
    {
        ScalpSignal? Detect(MinuteBar[] bars)
        {
            if (direction < 0) bars = bars.Select(Mirror).ToArray();
            if (market == "india") return ScalpSignals.Detect(market, FlatSeed, bars, []);
            var open = new DateTimeOffset(2026, 6, 15, 13, 30, 0, TimeSpan.Zero);
            return ScalpSignals.Detect(market, FlatSeed.Select(Qqq).ToArray(), QqqBars(bars, open), []);
        }

        var bars = Excursion();
        var first = Assert.IsType<ScalpSignal>(Detect(bars[..15]));
        Assert.Equal(("EMA9", direction), (first.Setup, first.Direction));
        using var snapshot = JsonDocument.Parse(first.Snapshot);
        Assert.Equal(market == "india" ? 10m : .20m, snapshot.RootElement.GetProperty("pullback_displacement_points").GetDecimal());
        Assert.Equal(market == "india" ? 3m : 0m, snapshot.RootElement.GetProperty("ema_tolerance_points").GetDecimal());
        Assert.Null(Detect(Excursion(away: 1012.49m)[..15]));
        Assert.Null(Detect(Excursion(departureLow: market == "india" ? 1005.5m : 1002.5m)[..15]));
        Assert.Null(Detect(bars[..20]));
        Assert.Equal("EMA9", Detect(bars)?.Setup);
        Assert.Equal("EMA21", Detect(Excursion(1002)[..15])?.Setup);
        Assert.Null(Detect(Excursion(1002)[..20]));
        if (market == "india")
        {
            Assert.Equal("EMA9 (near 3.00 pts)", Detect(Excursion(1009)[..15])?.Setup);
            Assert.Null(Detect(Excursion(1009.01m)[..15]));
        }
        else Assert.Null(Detect(Excursion(1006.01m)[..15]));
    }

    [Theory]
    [InlineData("india", 1, "Session average bounce")]
    [InlineData("india", -1, "Session average rejection")]
    [InlineData("us", 1, "Session average bounce")]
    [InlineData("us", -1, "Session average rejection")]
    public void SessionAverageHasIndependentConfirmationAndAllowsStrongRecross(string market, int direction, string label)
    {
        ScalpSignal? Detect(bool recross, decimal open)
        {
            var bars = Enumerable.Range(0, 15).Select(i => i < 5 ? Bar(i) : i < 10
                ? recross ? Bar(i, 1000, 1100, 999, 1001) : Bar(i, 1010, 1022, 1009, 1020)
                : Bar(i, open, 1032, 1011, 1030)).ToArray();
            if (direction < 0) bars = bars.Select(Mirror).ToArray();
            if (market == "india") return ScalpSignals.Detect(market, FlatSeed, bars, []);
            var usOpen = new DateTimeOffset(2026, 6, 15, 13, 30, 0, TimeSpan.Zero);
            return ScalpSignals.Detect(market, FlatSeed.Select(Qqq).ToArray(), QqqBars(bars, usOpen), []);
        }
        var bounce = Assert.IsType<ScalpSignal>(Detect(false, 1011));
        Assert.Equal(("mean", label, direction), (bounce.Source, bounce.Setup, bounce.Direction));
        Assert.Equal(bounce.Mean - (market == "india" ? 2m : .04m) * direction, bounce.Stop);
        var cross = Assert.IsType<ScalpSignal>(Detect(true, 1011));
        Assert.Equal(label + (direction == 1 ? " (reclaim)" : " (failed reclaim)"), cross.Setup);
        Assert.Null(Detect(true, 1029));
    }

    [Fact]
    public void AverageSignalDoesNotReuseAnExitCloseOrGetAnEmaLabel()
    {
        var bars = Enumerable.Range(0, 15).Select(i => i < 5 ? Bar(i) : i < 10
            ? Bar(i, 1000, 1100, 999, 1001) : Bar(i, 1011, 1032, 1011, 1030)).ToArray();
        var session = new ScalpSession
        {
            Day = new(2026, 6, 15), Market = "india", Open = Open, Close = Open.AddMinutes(375),
            Seed = FlatSeed, EmaBuffer = 3, Bars = [.. bars[..14]], TargetRule = ScalpTargetRule.Fixed50,
            PullbackRule = ScalpPullbackRule.FirstReturn10,
            Closed = [new("ema", "CALL", Open.AddMinutes(10), Open.AddMinutes(15), 12, "stop")]
        };
        Assert.Null(session.Step(new(Open.AddMinutes(15), bars[14])));
        var setup = Assert.Single(session.Events);
        Assert.Equal("Session average bounce (reclaim)", setup.Detail);
        Assert.Equal("Session average close already used for an exit.", setup.NotReviewed);
    }

    [Fact]
    public void BlockedFirstTouchStaysConsumedAcrossResumeAndTimelineReconstruction()
    {
        var bars = Excursion();
        var session = new ScalpSession
        {
            Day = new(2026, 6, 15), Market = "india", Open = Open, Close = Open.AddMinutes(375),
            Seed = FlatSeed, Bars = [.. bars[..14]], EmaBuffer = 3, TargetRule = ScalpTargetRule.Fixed50,
            PullbackRule = ScalpPullbackRule.FirstReturn10
        };
        Assert.Null(session.Step(new(Open.AddMinutes(15), bars[14], Scan: false)));
        Assert.Equal("ema: EMA9", Assert.Single(session.Events).Detail);
        var resumed = ScalpSession.Read(session.Save());
        for (int i = 15; i < 20; i++)
            Assert.Null(resumed.Step(new(Open.AddMinutes(i + 1), bars[i])));
        Assert.Single(resumed.Events);
        resumed.Finished = true;
        resumed.Events.Clear();
        resumed.ScanCount = null;
        Assert.Equal("ema: EMA9", Assert.Single(resumed.Timeline(true).Events).Detail);
    }

    private static MinuteBar[] TripleBottom(int n = 15)
    {
        var bars = Flat(n);
        foreach (int i in new[] { 2, 6, 10 }) bars[n - 15 + i] = Bar(n - 15 + i, l: 990);
        foreach (int i in new[] { 4, 8 }) bars[n - 15 + i] = Bar(n - 15 + i, h: 1005);
        bars[^1] = Bar(n - 1, 1000, 1007, 999, 1006);
        return bars;
    }

    private static MinuteBar[] DoubleTop()
    {
        var bars = TripleBottom().Select(Mirror).ToArray();
        bars[2] = Bar(2);
        bars[4] = Bar(4);
        return bars;
    }

    // Reference bytes from astra.prompt(strategy.snapshot(...)) on these synthetic OHLC prefixes.
    private static string Digest(string json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();

    [Theory]
    [InlineData(1, "a974543a7f9193d450b97888de3d1582d91468016437c6cc6b629ae75b989a54",
        "8eb853480b7fb10f583d7887b00214324d90aa49f25f18ff0acf793a04facd26", "eb8d5a6338af4161fca276d3ffdfc561f101f73d3c91d3820e229b7ed7904c71")]
    [InlineData(-1, "f8e8b78ec2d749eb39cb248b8006aef17cf277d193ab0b3182be23f89de55352",
        "4f356641eb12a91eb9df65ce9906f31bfc8b0f2bab876b54a00e47a092645274", "b292415f603c2d55310eb7fda5829b33dde2f0cf8b5f0a89a20530fcf5d94fee")]
    public void MergedPullbacksMatchPythonSnapshotBytes(int direction, string original, string floor, string digest)
    {
        var bars = direction == 1 ? Pullback() : Pullback().Select(Mirror).ToArray();
        var seed = direction == 1 ? RisingSeed : RisingSeed.Select(c => 2000 - c).ToArray();
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", seed, bars, [], pullbackRule: Legacy));
        Assert.Equal(("ema", "EMA9+EMA21+VWAP", direction), (hit.Source, hit.Setup, hit.Direction));
        Assert.Equal(hit.Mean - 2 * direction, hit.Stop);
        Assert.Equal(digest, Digest(hit.Snapshot));
        Assert.Equal(original, Digest(ScalpSignals.Detect("india", seed, bars, [], targetRule: ScalpTargetRule.TwoR, pullbackRule: Legacy)!.Snapshot));
        Assert.Equal(floor, Digest(ScalpSignals.Detect("india", seed, bars, [], targetRule: ScalpTargetRule.TwoRWithFloor, pullbackRule: Legacy)!.Snapshot));
        Assert.Null(ScalpSignals.Detect("india", seed, [.. bars, Bar(15)], [], pullbackRule: Legacy));
    }

    [Fact]
    public void SavedSessionKeepsItsTouchRuleWhenRebuildingHistory()
    {
        var bars = Pullback();
        for (int i = 10; i < 15; i++) bars[i] = bars[i] with { Low = 1008.1m };
        var original = new ScalpSession
        {
            Day = new(2026, 6, 15), Market = "india", Open = Open, Close = Open.AddMinutes(375),
            Bars = [.. bars], Seed = FlatSeed, Finished = true
        };
        var legacy = JsonSerializer.SerializeToNode(original)!.AsObject();
        legacy.Remove(nameof(ScalpSession.EmaBuffer));
        Assert.Empty(ScalpSession.Read(legacy.ToJsonString()).Timeline(true).Events);
        var current = new ScalpSession
        {
            Day = original.Day, Market = original.Market, Open = Open, Close = original.Close,
            Seed = FlatSeed, Bars = [.. bars[..14]], EmaBuffer = ScalpSignals.NiftyEmaBuffer
        };
        var resumed = ScalpSession.Read(current.Save());
        var setup = resumed.Step(new(Open.AddMinutes(15), bars[14]));
        Assert.Equal("EMA9 (near 2.50 pts)", setup?.Setup);
        Assert.NotNull(resumed.Reviewing);
        Assert.Null(resumed.Position);
    }

    [Fact]
    public void RolloverCarriesEmaButResetsMeanAndClosedHistory()
    {
        decimal[] seed = [.. RisingSeed, 1000, 1010, 1020];
        var bars = Enumerable.Range(0, 15).Select(i => i < 5 ? Bar(i, 1020, 1021, 1019, 1020) :
            i < 10 ? Bar(i, 1020, 1031, 1019, 1030) : Bar(i, 1030, 1041, 995, 1040)).ToArray();
        var yesterday = new ClosedScalp("ema", "PUT", Open.AddDays(-3), Open.AddDays(-3).AddHours(1), -50, "daily_loss");
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", seed, bars, [yesterday], pullbackRule: Legacy));
        Assert.Equal(1024, hit.Mean);
        using var snapshot = JsonDocument.Parse(hit.Snapshot);
        Assert.Equal("[24986.43,24976.71,24965.56]", snapshot.RootElement.GetProperty("history")[0][1].GetRawText());
        Assert.Empty(snapshot.RootElement.GetProperty("previous_closed").EnumerateArray());
    }

    [Theory]
    [InlineData(1, "Triple bottom")]
    [InlineData(-1, "Triple top")]
    public void FreshBreakBeatsEmaAndRequiresNoCandle(int direction, string pattern)
    {
        var bars = TripleBottom();
        bars[9] = Bar(9, c: 1001);
        if (direction < 0) bars = bars.Select(Mirror).ToArray();
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", FlatSeed, bars, []));
        Assert.Equal(("breakout", pattern, direction, 1000m - direction * 3),
            (hit.Source, hit.Setup, hit.Direction, hit.Stop));
        Assert.Contains("\"candle_patterns\":[]", hit.Snapshot);
        var following = bars[^1] with { Start = Open.AddMinutes(15) };
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, [.. bars, following], []));
        bars[14] = bars[14] with { Close = 1000 + 5 * direction };
        Assert.Equal("ema", ScalpSignals.Detect("india", FlatSeed, bars, [], pullbackRule: Legacy)?.Source);
    }

    [Fact]
    public void BreakoutBoundsAreInclusiveAndDoNotCapEma()
    {
        var bars = TripleBottom();
        foreach (decimal risk in new[] { 2m, 25m, 25.01m })
        {
            bars[14] = Bar(14, 1006, 1007, 1008 - risk, 1006);
            var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", FlatSeed, bars, [], pullbackRule: Legacy));
            Assert.Equal(risk <= 25 ? "breakout" : "ema", hit.Source);
        }
        bars = Excursion(1000)[..15];
        bars[14] = Bar(14, 1010, 1080, 985, 1080);
        var ema = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", RisingSeed, bars, []));
        Assert.Equal("ema", ema.Source);
        Assert.True(1080 - ema.Stop > 25);
    }

    [Fact]
    public void DoubleTopWaitsTwoMinutesUsesConfirmationAndNeverIncludesFutureTrades()
    {
        var seed = Enumerable.Repeat(980m, 40).ToArray();
        MinuteBar[] bars = [.. DoubleTop(), Bar(15, 994, 995, 993, 994), Bar(16, 994, 994, 990, 990)];
        var prior = new ClosedScalp("ema", "CALL", Open.AddMinutes(15), Open.AddMinutes(16), -49, "stop");
        var future = prior with { ExitTime = Open.AddMinutes(18), Points = 999 };
        Assert.Null(ScalpSignals.Detect("india", seed, bars[..15], []));
        Assert.Null(ScalpSignals.Detect("india", seed, bars[..16], [prior]));
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", seed, bars, [prior, future]));
        Assert.Equal(("Double top", -1, 996m), (hit.Setup, hit.Direction, hit.Stop));
        Assert.Contains("\"asof_ist\":\"09:32\"", hit.Snapshot);
        Assert.Contains("\"broke\":\"09:30\"", hit.Snapshot);
        Assert.Contains("\"effective_stop_distance\":1.0,\"stop_inside_noise\":true", hit.Snapshot);
        Assert.Equal("a48e139badaaa36f0ab931c618d90b8dc372d76e19eaec7688af1f1cdaafd943",
            Digest(ScalpSignals.Detect("india", seed, bars, [prior, future], targetRule: ScalpTargetRule.TwoR, pullbackRule: Legacy)!.Snapshot));
        Assert.Contains("\"target_reference\":24940.0", hit.Snapshot);
        MinuteBar[] late = [.. bars[..16], Bar(16, 994, 995, 993, 994), Bar(17, 994, 994, 990, 990)];
        Assert.Null(ScalpSignals.Detect("india", seed, late, []));
    }

    [Fact]
    public void ImmediateConfirmationConsumesPendingBreakAndAnExitDoesNotChangeTechnicalDetection()
    {
        var bars = DoubleTop();
        bars[14] = Bar(14, 1000, 1000, 994, 994);
        var prior = new ClosedScalp("ema", "CALL", Open.AddMinutes(10), Open.AddMinutes(15), -10, "stop");
        Assert.Equal("ema", ScalpSignals.Detect("india", FlatSeed, Excursion()[..15], [prior])?.Source);
        Assert.Equal("Double top", ScalpSignals.Detect("india", FlatSeed, bars, [prior])?.Setup);
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, [.. bars, Bar(15, 994, 994, 990, 990)], [prior]));
    }

    [Theory]
    [InlineData("open", "Position already open.")]
    [InlineData("loss", "Daily loss limit reached.")]
    [InlineData("profit", "Daily profit limit reached.")]
    [InlineData("cap", "Five-entry limit reached.")]
    [InlineData("exit", "EMA close already used for an exit.")]
    [InlineData("paused", "Entries paused or feed not ready.")]
    public void TechnicalSetupSurvivesEntryGatesWithoutAuthorizingAnotherReview(string gate, string reason)
    {
        var bars = Pullback();
        var session = new ScalpSession
        {
            Day = new(2026, 6, 15), Market = "india", Open = Open, Close = Open.AddMinutes(375),
            Seed = RisingSeed, Bars = [.. bars[..14]], DayLocked = gate is "loss" or "profit",
            Points = gate == "loss" ? -50 : gate == "profit" ? 100 : 0
        };
        if (gate == "open")
            session.Position = new("ema", "EMA9", 1, Open.AddMinutes(10), 1010, 990, 1050, false);
        if (gate == "cap")
            for (int i = 0; i < 5; i++)
                session.Closed.Add(new("breakout", "CALL", Open.AddMinutes(i), Open.AddMinutes(i + 1), 0, "stop"));
        if (gate == "exit")
            session.Closed.Add(new("ema", "PUT", Open.AddMinutes(10), Open.AddMinutes(15), -10, "stop"));

        Assert.Null(session.Step(new(Open.AddMinutes(15), bars[^1], Scan: gate != "paused")));
        var detected = Assert.Single(session.Events);
        Assert.Equal(("setup", "ema: EMA9+EMA21+VWAP", "CALL", reason),
            (detected.Kind, detected.Detail, detected.Side, detected.NotReviewed));
        Assert.Null(session.Reviewing);
        Assert.Null(detected.Message);
        Assert.Equal(1, session.ScanCount);
    }

    [Fact]
    public void EarlierTimelineCanRecoverSignalsWithoutEditingTheRecordedLedger()
    {
        var session = new ScalpSession
        {
            Day = new(2026, 6, 15), Market = "india", Open = Open, Close = Open.AddMinutes(375),
            Seed = RisingSeed, Bars = [.. Pullback()], Finished = true, Points = -50, DayLocked = true,
            Closed = [new("ema", "PUT", Open.AddMinutes(10), Open.AddMinutes(19), -50, "daily_loss")]
        };
        var before = session.Save();
        var timeline = session.Timeline(true);
        Assert.True(timeline.Reconstructed);
        Assert.Equal("Position already open.", Assert.Single(timeline.Events).NotReviewed);
        Assert.Equal(before, session.Save());
        Assert.Empty(session.Timeline(false).Events);
    }

    [Fact]
    public void FallingWedgeUsesSixPivotsAndRejectsPriorPiercingClose()
    {
        var bars = Flat(25);
        for (int i = 0; i < 14; i++)
        {
            decimal value = 1020 - i;
            decimal high = value + (i is 2 or 6 or 10 ? 4 : 1);
            decimal low = value - (i is 4 or 8 or 12 ? 12 - i / 2 : 1);
            bars[10 + i] = Bar(10 + i, value, high, low, value);
        }
        bars[24] = Bar(24, 1007, 1013, 1006, 1013);
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("india", FlatSeed, bars, []));
        Assert.Equal(("Falling wedge", 1004m), (hit.Setup, hit.Stop));
        Assert.Contains("\"level\":25010.0,\"start\":\"09:27\",\"broke\":\"09:40\"", hit.Snapshot);
        bars[23] = Bar(23, 1007, 1012, 1006, 1012);
        Assert.NotEqual("Falling wedge", ScalpSignals.Detect("india", FlatSeed, bars, [])?.Setup);
    }

    [Fact]
    public void MirroredCandleCombinationsPreservePythonOrdering()
    {
        MinuteBar[] bars = [.. Flat(12), Bar(12, 1000, 1000, 997, 997),
            Bar(13, 997, 997, 995, 995), Bar(14, 995, 1005, 995, 1005)];
        Assert.Equal(["Bullish engulfing", "Tweezer bottom", "Bullish marubozu breakout"],
            ScalpPatterns.Candles(bars, 15, 1, ScalpPatterns.Noise(bars, 15)));
        var inverse = bars.Select(Mirror).ToArray();
        Assert.Equal(["Bearish engulfing", "Tweezer top", "Bearish marubozu breakdown"],
            ScalpPatterns.Candles(inverse, 15, -1, ScalpPatterns.Noise(inverse, 15)));
    }

    [Fact]
    public void RejectsIncompleteOrInvalidHistoryAndUsesInclusiveSetupWindows()
    {
        Assert.Null(ScalpSignals.Detect("india", RisingSeed[..39], Pullback(), []));
        Assert.Null(ScalpSignals.Detect("india", RisingSeed, Pullback()[..14], []));
        var bars = Pullback();
        bars[6] = bars[7];
        Assert.Null(ScalpSignals.Detect("india", RisingSeed, bars, []));
        bars[6] = Bar(6, l: 1001);
        Assert.Null(ScalpSignals.Detect("india", RisingSeed, bars, []));
        MinuteBar[] Late(int n) => [.. Flat(n - 10), .. Excursion()[5..15]
            .Select((b, i) => b with { Start = Open.AddMinutes(n - 10 + i) })];
        Assert.Equal("ema", ScalpSignals.Detect("india", FlatSeed, Late(225), [])?.Source);
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, Late(230), []));
        Assert.Equal("breakout", ScalpSignals.Detect("india", FlatSeed, TripleBottom(255), [])?.Source);
        Assert.Null(ScalpSignals.Detect("india", FlatSeed, TripleBottom(256), []));
    }

    [Theory]
    [InlineData(1, 14)]
    [InlineData(6, 13)]
    public void QqqUsesExchangeTimeAndSignedScaledRiskWithoutExposingUnshiftedPrices(int month, int utcHour)
    {
        var open = new DateTimeOffset(2026, month, 15, utcHour, 30, 0, TimeSpan.Zero);
        var bars = QqqBars(Excursion(1002)[..15], open);
        var seed = RisingSeed.Select(Qqq).ToArray();
        var prior = new ClosedScalp("ema", "PUT", open.AddMinutes(8), open.AddMinutes(12), -0.5m, "stop");
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("us", seed, bars, [prior]));
        Assert.Equal(0.04m, hit.Mean - hit.Stop);
        Assert.Equal(-1m, ScalpSignals.Distance("us", bars[0].Open, -50));
        Assert.Equal(0.51m, ScalpSignals.Distance("us", 505m, 25));
        Assert.Contains("\"asof_et\":\"09:45\"", hit.Snapshot);
        Assert.DoesNotContain("minimum_target_points", hit.Snapshot);
        Assert.DoesNotContain("fixed_target_points", hit.Snapshot);
        Assert.Contains("target_2r_reference", hit.Snapshot);
        Assert.Contains("\"entry_time\":\"09:38\",\"exit_bar_end\":\"09:42\"", hit.Snapshot);
        Assert.Contains("\"history\":[[[25000.0,", hit.Snapshot);
        Assert.Contains("\"already_down_25\":true,\"daily_loss_room\":1.0,\"daily_profit_room\":5.0", hit.Snapshot);
        var previous = ScalpSignals.Detect("us", seed, bars, [prior], qqqLossRate: .004m, qqqProfitRate: null)!;
        Assert.Contains("\"daily_loss_room\":1.5,\"daily_profit_room\":2.5", previous.Snapshot);
        var legacy = ScalpSignals.Detect("us", seed, bars, [prior], qqqLossRate: null, qqqProfitRate: null)!;
        Assert.Contains("\"daily_loss_room\":0.5,\"daily_profit_room\":2.5", legacy.Snapshot);
        Assert.Equal((legacy.Stop, legacy.Setup), (hit.Stop, hit.Setup));
        Assert.DoesNotContain("2026-", hit.Snapshot);
        Assert.Equal(hit.Setup, ScalpSignals.Detect("us", seed, bars, [prior with { Points = -1m }])?.Setup);
    }

    [Fact]
    public void QqqBreakoutUsesOpeningScaleForBothBufferAndMaximumRisk()
    {
        var open = new DateTimeOffset(2026, 6, 15, 13, 30, 0, TimeSpan.Zero);
        var seed = FlatSeed.Select(Qqq).ToArray();
        var bars = QqqBars(TripleBottom(), open);
        bars[^1] = bars[^1] with { Low = 499.66m };
        var hit = Assert.IsType<ScalpSignal>(ScalpSignals.Detect("us", seed, bars, []));
        Assert.Equal(("breakout", "Triple bottom", 499.62m), (hit.Source, hit.Setup, hit.Stop));
        Assert.Contains("\"risk_at_close\":0.5,", hit.Snapshot);
        bars[^1] = bars[^1] with { Low = 499.65m };
        Assert.Equal("ema", ScalpSignals.Detect("us", seed, bars, [], pullbackRule: Legacy)?.Source);
    }
}
