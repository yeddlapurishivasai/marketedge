using System.Text.Json;
using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Bar = MarketEdge.Api.Services.IndexLevelCalculator.Bar;
using static MarketEdge.Api.UnitTests.Services.OptionChainTests;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class IndexAnalysisTests
{
    private const string Index = "NIFTY50";
    private const string Valid = """
        {"targets":[{"role":"day","travelLowPct":-0.5,"travelHighPct":1,"closeLowPct":0.1,"closeHighPct":0.7,"direction":"Bullish","factor":"trend"},
        {"role":"expiry","travelLowPct":-2,"travelHighPct":1.5,"closeLowPct":-1.6,"closeHighPct":-0.3,"direction":"Bearish","factor":"volatility"}],"risk":"gaps"}
        """;
    private static readonly RangeEvidence Missing = IndexRangeEngine.Evidence(null, null, DateOnly.FromDateTime(Now.Date));
    private static readonly IOptions<AzureAiFoundryOptions> Deployment = Options.Create(new AzureAiFoundryOptions
    {
        Model = "test-model", InputUsdPerMillionTokens = 2, OutputUsdPerMillionTokens = 6
    });

    private static AnalysisInputs Inputs(bool live = true, bool merged = false)
    {
        var days = Enumerable.Range(-42, 42).Select(i => Now.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();
        var daily = new List<Bar>();
        var intraday = new List<Bar>();
        var spot = 25000m;
        foreach (var date in days)
        {
            var at = new DateTimeOffset(date.Date, Now.Offset);
            var change = (daily.Count % 7 - 3) * 60;
            daily.Add(new(at, spot + 340, spot - 310, spot + change, spot));
            for (var i = 0; i < 54; i++)
                intraday.Add(new(at.AddHours(11).AddMinutes(i * 5), spot + 250, spot - 245,
                    spot + change * (i + 1) / 54, spot + change * i / 54));
            spot += change;
        }
        var day = Now.AddHours(4).AddMinutes(27);
        var target = merged ? day : day.AddDays(6);
        var slot = new AnalysisSlot("W1", 5, DateOnly.FromDateTime(target.Date), target, merged ? 1 : 5, null, null);
        var levels = new OptionLevelSummary(25001, live ? Now : day.AddDays(-1), live ? "live" : "last-session",
            [], [], [], null, null);
        return new(Index, levels, live ? Now : Now.AddHours(-3), day, "Today", [slot],
            [], daily, intraday, [], [], null, new Dictionary<DateOnly, OptionsExchangeSession>(), Now.UtcDateTime);
    }

    private static AnalysisMarket Market(AnalysisInputs input) => new(input.Levels, input.Cutoff, input.DayTarget,
        input.DayLabel, input.Slots, [], IndexRangeEngine.Statistics(input), []);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void DistinctPathsContainTheAnchorAndAllShorterScenarios(bool live, bool merged)
    {
        var input = Inputs(live, merged);
        var plan = IndexRangeEngine.Build(input, input.Slots.Single(), Missing, Market(input));
        plan.Complete.Should().BeTrue();
        plan.EffectiveWeight.Should().Be(0);
        plan.Groups.Select(x => x.Role).Should().Equal(merged ? new[] { "day-expiry" } : ["day", "expiry"]);
        foreach (var item in plan.Groups.SelectMany(g => g.Cases).Select(c => c.Outlook))
        {
            item.Travel.Low.Should().BePositive().And.BeLessThanOrEqualTo(Math.Min(input.Levels.Spot, item.Close.Low));
            item.Travel.High.Should().BeGreaterThanOrEqualTo(Math.Max(input.Levels.Spot, item.Close.High));
            item.Close.High.Should().BeGreaterThan(item.Close.Low);
            item.Direction.Should().BeOneOf("Bullish", "Neutral", "Bearish");
            if (item.Role == "expiry")
            {
                item.Travel.Low.Should().BeLessThanOrEqualTo(plan.Groups[0].Cases.Min(c => c.Outlook.Travel.Low));
                item.Travel.High.Should().BeGreaterThanOrEqualTo(plan.Groups[0].Cases.Max(c => c.Outlook.Travel.High));
            }
        }
    }

    [Fact]
    public void NoDailyProxyForLiveTravelAndNoInventedExpiryWhenCalendarIsIncomplete()
    {
        var input = Inputs() with { Intraday = [] };
        var result = IndexRangeEngine.Build(input, input.Slots[0], Missing, Market(input));
        result.Complete.Should().BeFalse();
        result.Groups.Should().BeEmpty();
        input = Inputs();
        var partial = IndexRangeEngine.Build(input, input.Slots[0] with { Expiry = null, TargetAt = null },
            Missing, Market(input));
        partial.Complete.Should().BeFalse();
        partial.Groups.Single().Cases.First().Outlook.Role.Should().Be("day");
    }

    [Fact]
    public void LateSessionUsesMatchedKnownOfficialCloseNotFinalMinuteAndRejectsUnmatchedWindows()
    {
        var data = Inputs(merged: true);
        var known = data.Daily.Select((bar, i) => new IndexPePoint(DateOnly.FromDateTime(bar.At.Date),
            null, null, i == 0 ? 25900.60m : bar.Close, data.Cutoff.UtcDateTime.AddMinutes(-5), "official")).ToArray();
        known[1] = known[1] with { Close = 10000, CapturedAt = data.Cutoff.UtcDateTime.AddMinutes(1) };
        var valuation = new IndexTechnicalsResult(Index, "all", known[0].Date, known[^1].Date,
            null, null, null, null, "historical", null, null, null, known, [], null, data.Cutoff.UtcDateTime);
        var notes = new List<string>();
        var matched = IndexRangeEngine.MatchCloses(data, valuation, notes);
        matched.Daily[0].Close.Should().Be(25900.60m);
        matched.Daily[1].Close.Should().Be(data.Daily[1].Close);
        notes.Should().ContainSingle(x => x.Contains("proxies"));
        IndexRangeEngine.MatchCloses(data, valuation with { IndexCode = "SENSEX" }, []).Daily
            .Should().BeEquivalentTo(data.Daily);
        var changed = data with { Intraday = data.Intraday.Select(b => b with { Close = 25939.65m }).ToArray() };
        RangePlan Plan(AnalysisInputs x) => IndexRangeEngine.Build(x, x.Slots[0], Missing, Market(x));
        Plan(data).Should().BeEquivalentTo(Plan(changed));
        var unmatched = data with { Daily = data.Daily.Skip(1).ToArray() };
        Plan(unmatched).Groups[0].Cases[0].Outlook.Samples.Should().Be(data.Daily.Count - 1);
    }

    [Fact]
    public void OpeningEvidenceUsesOnlyCompletedCandlesForAGapReversal()
    {
        var data = Inputs(merged: true);
        var open = Now.Date.AddHours(9).AddMinutes(15);
        var start = new DateTimeOffset(open, KiteRead.Ist);
        var date = DateOnly.FromDateTime(open);
        data = data with
        {
            Sessions = new Dictionary<DateOnly, OptionsExchangeSession> { [date] = new()
                { IsTradingDay = true, OpenTime = new(9, 15), CloseTime = new(15, 30), SessionDate = date } },
            Daily = [new(start.AddDays(-1), 26000, 25800, 25931.5m)],
            Intraday = [new(start, 26027, 25974, 26005, 26017),
                new(start.AddMinutes(5), 26050, 25978, 25984, 26005),
                new(start.AddMinutes(10), 25989, 25948, 25950, 25984),
                new(start.AddMinutes(15), 25953, 25923, 25939, 25950)]
        };
        var early = IndexRangeEngine.Statistics(data with { Cutoff = start.AddMinutes(7) });
        early.CompletedBars.Should().Be(1);
        early.OpeningBreak.Should().BeNull();
        early.OpeningLow.Should().BeNull();
        early.Reversal.Should().BeNull();
        var stats = IndexRangeEngine.Statistics(data with { Cutoff = start.AddMinutes(20) });
        stats.GapFilled.Should().BeTrue();
        stats.OpeningBreak.Should().Be("below");
        stats.Reversal.Should().BeTrue();
        stats.OpeningLow.Should().Be(25948);
    }

    [Fact]
    public void WalkForwardMeasuresTravelAndTerminalCoverageIndependently()
    {
        var input = Inputs(false, true);
        var outcomes = new List<(bool Path, bool Terminal, decimal TravelWidth, decimal CloseWidth)>();
        for (var i = 12; i < input.Daily.Count; i++)
        {
            var heldOut = input.Daily[i];
            var end = heldOut.At.AddHours(15.5);
            var slot = input.Slots[0] with { Expiry = DateOnly.FromDateTime(end.Date), TargetAt = end };
            var sample = input with
            {
                Levels = input.Levels with { Spot = input.Daily[i - 1].Close, SpotObservedAt = input.Daily[i - 1].At.AddHours(15.5) },
                DayTarget = end, Cutoff = end.AddHours(-7), Daily = input.Daily.Take(i).ToArray(), Intraday = [], Slots = [slot]
            };
            var outlook = IndexRangeEngine.Build(sample, slot, Missing, Market(sample)).Groups.Single().Cases[0].Outlook;
            outlook.Samples.Should().Be(i - 1);
            outcomes.Add((heldOut.High <= outlook.Travel.High && heldOut.Low >= outlook.Travel.Low,
                heldOut.Close >= outlook.Close.Low && heldOut.Close <= outlook.Close.High,
                outlook.Travel.High - outlook.Travel.Low, outlook.Close.High - outlook.Close.Low));
        }
        outcomes.Should().OnlyContain(o => o.TravelWidth >= o.CloseWidth && o.CloseWidth > 0);
        outcomes.Count(o => o.Path).Should().NotBe(outcomes.Count(o => o.Terminal));
    }

    [Theory]
    [InlineData("{}", 100, 50)]
    [InlineData(Valid, 2501, 50)]
    [InlineData(Valid, 100, 801)]
    [InlineData("""{"targets":[{"role":"day","id":"base","factor":"path"}],"reference":null,"risk":"gaps"}""", 100, 50)]
    public async Task InvalidOrOverBudgetForecastCannotOverrideEvidence(string output, int tokensIn, int tokensOut)
    {
        var input = Inputs();
        var market = Market(input);
        var ai = new Mock<IAzureAiFoundryClient>();
        ai.Setup(x => x.CreateTransientResponseAsync(It.IsAny<string>(), It.IsAny<string>(), 800, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FoundryResponse(output, new(tokensIn, tokensOut)));
        var forecaster = new IndexAiForecaster(ai.Object, Deployment, new AiAnalysisCostCalculator(Deployment));
        var error = await Record.ExceptionAsync(() => forecaster.ForecastAsync(Index, input.Slots[0], market, Missing, default));
        error.Should().Match(e => e is JsonException || e is InvalidOperationException);
        ai.Invocations.Count.Should().Be(1);
    }

    [Theory]
    [InlineData("\"expiry\"", "\"day\"")]
    [InlineData("\"travelLowPct\":-0.5", "\"travelLowPct\":0.05")]
    [InlineData("\"travelLowPct\":-2", "\"travelLowPct\":-100")]
    [InlineData("\"travelHighPct\":1.5", "\"travelHighPct\":0.8")]
    [InlineData("\"closeHighPct\":0.7", "\"closeHighPct\":1.1")]
    [InlineData("\"closeLowPct\":0.1", "\"closeLowPct\":0.7")]
    [InlineData("\"Bullish\"", "\"Neutral\"")]
    [InlineData("\"Bearish\"", "\"Bullish\"")]
    [InlineData("\"trend\"", "\"earnings\"")]
    [InlineData("\"risk\":\"gaps\"", "\"risk\":\"gaps\",\"reference\":\"r-base\"")]
    public Task RejectsUnusableIndependentForecasts(string from, string to) =>
        InvalidOrOverBudgetForecastCannotOverrideEvidence(Valid.Replace(from, to), 500, 110);

    [Fact]
    public void WeightsAffectExpiryTiltOnlyAndApplyOnceToMergedTargets()
    {
        foreach (var merged in new[] { true, false })
        {
            var input = Inputs(merged: merged);
            var slot = input.Slots[0] with { Id = "M3", FundamentalPct = 50 };
            RangePlan Blend(decimal signal) => IndexRangeEngine.Build(input, slot,
                Missing with { Coverage = .8m, FundamentalSignal = signal }, Market(input));
            var positive = Blend(1);
            var negative = Blend(-1);
            positive.EffectiveWeight.Should().Be(40);
            if (!merged) positive.Groups[0].Should().BeEquivalentTo(negative.Groups[0]);
            var up = positive.Groups[^1].Cases[0].Outlook.Close;
            var down = negative.Groups[^1].Cases[0].Outlook.Close;
            up.Low.Should().BeGreaterThan(down.Low);
            (up.High - up.Low).Should().BeApproximately(down.High - down.Low, .02m);
        }
    }

    private sealed class ProviderHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            body.RootElement.GetProperty("store").GetBoolean().Should().BeFalse();
            body.RootElement.TryGetProperty("tools", out _).Should().BeFalse();
            body.RootElement.GetProperty("max_output_tokens").GetInt32().Should().Be(800);
            var format = body.RootElement.GetProperty("text").GetProperty("format");
            format.GetProperty("type").GetString().Should().Be("json_schema");
            format.GetProperty("strict").GetBoolean().Should().BeTrue();
            var schema = format.GetProperty("schema");
            var properties = schema.GetProperty("properties");
            var item = properties.GetProperty("targets").GetProperty("items");
            foreach (var obj in new[] { schema, item })
            {
                obj.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
                obj.GetProperty("required").EnumerateArray().Select(x => x.GetString()).Should()
                    .BeEquivalentTo(obj.GetProperty("properties").EnumerateObject().Select(x => x.Name));
            }
            item.GetProperty("properties").GetProperty("role").GetProperty("enum").EnumerateArray()
                .Select(x => x.GetString()).Should().Contain("day-expiry");
            properties.TryGetProperty("reference", out _).Should().BeFalse();
            item.GetProperty("properties").TryGetProperty("id", out _).Should().BeFalse();
            using var input = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
            input.RootElement.GetProperty("targets").GetArrayLength().Should().Be(1);
            var output = """
                {"targets":[{"role":"day-expiry","travelLowPct":-1.45,"travelHighPct":0.73,
                    "closeLowPct":-0.9,"closeHighPct":0.15,"direction":"Neutral","factor":"horizon"}],"risk":"coverage"}
                """;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status = "completed",
                    output = new object[] { new { type = "reasoning", content = (object?)null },
                        new { type = "message", content = new[] { new { type = "output_text", text = output } } } },
                    usage = new { input_tokens = 700, output_tokens = 65 } }))
            };
        }
    }

    private sealed class FailedProvider(System.Net.HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private provider details") });
    }

    [Theory]
    [InlineData(400, "rejected")]
    [InlineData(401, "denied")]
    [InlineData(404, "not found")]
    [InlineData(429, "quota")]
    [InlineData(503, "unavailable")]
    public async Task FoundryFailurePreservesStatusWithoutDisclosingTheResponse(int status, string hint)
    {
        using var http = new HttpClient(new FailedProvider((System.Net.HttpStatusCode)status));
        var options = Options.Create(new AzureAiFoundryOptions { Endpoint = "https://example.test/", Model = "mock", ApiKey = "fixture" });
        var client = new AzureAiFoundryClient(http, options);
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateTransientResponseAsync(
            "JSON only", "{}", 800, IndexAiForecaster.ResponseFormat, default));
        exception.Message.Should().NotContain("private provider details");
        IndexAnalysisService.ProviderFailure(exception.StatusCode).Should().Contain($"HTTP {status}").And.Contain(hint);
    }

    [Fact]
    public async Task NextSessionExpiryIsOneIndependentForecastOverTheActualHttpClient()
    {
        var data = Inputs(false, true) with { DayLabel = "Next session", Cutoff = Now.AddDays(-1).AddHours(6) };
        var market = Market(data);
        using var http = new HttpClient(new ProviderHandler());
        var options = Options.Create(new AzureAiFoundryOptions { Endpoint = "https://example.test/", Model = "mock", ApiKey = "fixture" });
        var forecaster = new IndexAiForecaster(new AzureAiFoundryClient(http, options), options,
            new AiAnalysisCostCalculator(options));
        var result = await forecaster.ForecastAsync(Index, data.Slots[0], market, Missing, default);
        var outlook = result.Outlooks.Single();
        outlook.Label.Should().Be("Next session / Expiry");
        outlook.Travel.Should().Be(new PriceBand(24638.49m, 25183.51m));
        outlook.Close.Should().Be(new PriceBand(24775.99m, 25038.50m));
        outlook.Direction.Should().Be("Neutral");
        outlook.Samples.Should().BeNull();
        result.Cost.Should().BeNull();
    }

    [Fact]
    public async Task OnlyNewestTwentyAiOutputsSurvivePerSlotEvenWithEqualCompletionTimes()
    {
        using var db = DbContextFactory.Create();
        var store = new IndexAnalysisHistory(db, new Clock(Now));
        var first = new AnalysisRequest(Index, "W1", Guid.NewGuid());
        for (int i = 0; i < 22; i++)
        {
            var request = i == 0 ? first : new AnalysisRequest(Index, i == 21 ? "M1" : "W1", Guid.NewGuid());
            var (row, _) = await store.ClaimAsync("alice", request, default);
            var date = Now.AddDays(i + 1);
            var output = new PredictionOutput(Index, request.Slot, DateOnly.FromDateTime(date.Date), Now, Now, 5, 0,
                [new("day-expiry", "Next session / Expiry", date, new(24800, 25200), new(24900, 25100), "Neutral", 14)],
                null, null, [], [], "ai", "fixture", "v1", "v1", 100, 50, null);
            await store.CompleteAsync(row!, output, default);
        }
        var failed = await store.ClaimAsync("alice", first with { RequestId = Guid.NewGuid() }, default);
        await store.FailAsync(failed.Claim!);
        var results = await store.ListAsync("alice", Index, "W1", default);
        results.Select(x => x.Expiry).Should().Equal(Enumerable.Range(2, 20).Reverse()
            .Select(i => (DateOnly?)DateOnly.FromDateTime(Now.AddDays(i).Date)));
        (await store.ListAsync("alice", Index, "M1", default)).Should().ContainSingle();
        (await db.IndexAnalysisRuns.CountAsync(x => x.PredictionJson != null)).Should().Be(21);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync("alice", first, default));
    }

    [Fact]
    public async Task OvernightRunUsesFreshDailyHistoryInsteadOfTheMidnightQuoteAndStillProducesBothOutlooks()
    {
        using var db = await Prepare();
        await AddExpirySessions(db, Index);
        var clock = new Clock(DateTimeOffset.Parse("2026-12-17T00:50:00+05:30"));
        var daily = Inputs().Daily.Select(b => new object[] { b.At.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            b.Open!, b.High, b.Low, b.Close, 0 }).Append(["2026-12-16T00:00:00+0530", 25000, 25400, 24700, 25123, 0]);
        using var http = new HttpClient(new Fixture(Index) {
            Derivatives = true, Timestamp = "2026-12-17 00:01:00", Daily = daily.ToArray(),
            Future5 = Enumerable.Range(0, 5).Select(i => new object[] {
                $"2026-12-16T15:{5 + i * 5:D2}:00+0530", 25150, 25160, 25140, 25150, 500
            }).ToArray()
        });
        var provider = new Mock<IAzureAiFoundryClient>(MockBehavior.Strict);
        provider.Setup(x => x.CreateTransientResponseAsync(It.IsAny<string>(), It.IsAny<string>(), 800, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FoundryResponse(Valid, new(500, 70)));
        var forecaster = new IndexAiForecaster(provider.Object, Deployment, new AiAnalysisCostCalculator(Deployment));
        var chain = new OptionChainService(db, Settings, new OptionsTokenCipher(Settings), http, clock);
        var service = new IndexAnalysisService(db, chain, Settings, new(db, clock), new(db, clock),
            forecaster, new(db, clock), clock);
        var result = await service.RunAsync("alice", new(Index, "W1", Guid.NewGuid()), default);
        result.Error.Should().BeNull();
        result.Market!.Levels.Spot.Should().Be(25123);
        result.Market.Statistics.Atr14.Should().BePositive();
        result.Prediction!.Source.Should().Be("ai");
        result.Prediction.Outlooks.Select(x => x.Role).Should().Equal("day", "expiry");
        result.Prediction.Limitations.Should().Contain(x => x.Contains("daily close"));
        result.Prediction.Reference.Should().BeNull();
        var exits = result.Prediction.Stops!;
        exits[0].Put.Status.Should().Be("planning");
        exits[0].Symbol.Should().Be("NFO:NIFTY26DECFUT");
        exits[0].ExitBy.Should().Be(DateTimeOffset.Parse("2026-12-17T15:15:00+05:30"));
        exits[1].Put.Basis.Should().Be("spot");
        exits[0].Put.Spread!.Pair.Should().BeNull();
        var saved = await new IndexAnalysisHistory(db, clock).ListAsync("alice", Index, "W1", default);
        saved.Single().Stops.Should().BeEquivalentTo(exits);
        provider.Invocations.Should().ContainSingle();
    }

    [Fact]
    public async Task FreshKitePerRequestAndOneTransientSelectionWithNoBrokerOrAiReadsOnHistoryOrReplay()
    {
        using var db = await Prepare();
        await AddExpirySessions(db, Index);
        var data = Inputs();
        static object[] Candle(Bar b) => [b.At.ToString("yyyy-MM-ddTHH:mm:sszzz"), b.Open!, b.High, b.Low, b.Close, 0];
        var fixture = new Fixture(Index) { Derivatives = true, Daily = data.Daily.Select(Candle).ToArray(),
            Intraday = data.Intraday.Select(Candle).ToArray() };
        using var http = new HttpClient(fixture);
        var clock = new Clock(Now);
        var history = new IndexAnalysisHistory(db, clock);
        var ai = new Mock<IAzureAiFoundryClient>(MockBehavior.Strict);
        ai.SetupSequence(x => x.CreateTransientResponseAsync(It.IsAny<string>(), It.IsAny<string>(), 800, It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FoundryResponse(Valid, new(500, 70)))
            .ThrowsAsync(new HttpRequestException("private payload"));
        var forecaster = new IndexAiForecaster(ai.Object, Deployment, new AiAnalysisCostCalculator(Deployment));
        var chain = new OptionChainService(db, Settings, new OptionsTokenCipher(Settings), http, clock);
        var service = new IndexAnalysisService(db, chain, Settings, new(db, clock), new(db, clock), forecaster, history, clock);
        var request = new AnalysisRequest(Index, "W1", Guid.NewGuid());
        var result = await service.RunAsync("alice", request, default);
        result.Error.Should().BeNull();
        result.Prediction!.Source.Should().Be("ai");
        result.Prediction.Outlooks.Select(x => x.Role).Should().Equal("day", "expiry");
        result.Prediction.Outlooks.Select(x => x.Direction).Should().Equal("Bullish", "Bearish");
        result.Prediction.Outlooks[1].Travel.Should().Be(new PriceBand(24500.98m, 25376.02m));
        var baseline = result.Prediction.CalculatedOutlooks!;
        baseline.Should().HaveCount(2);
        baseline.Select(x => x.TargetAt).Should().Equal(result.Prediction.Outlooks.Select(x => x.TargetAt));
        baseline[1].Travel.Should().NotBe(result.Prediction.Outlooks[1].Travel);
        result.Prediction.Reference.Should().BeNull();
        var count = fixture.Requests.Count;
        count.Should().BePositive();
        var replay = await service.RunAsync("alice", request, default);
        replay.Replayed.Should().BeTrue();
        replay.Market.Should().BeNull();
        replay.Prediction.Should().BeEquivalentTo(result.Prediction);
        (await history.ListAsync("alice", Index, "W1", default)).Single().Should().BeEquivalentTo(result.Prediction);
        (await history.ListAsync("bob", Index, "W1", default)).Should().BeEmpty();
        fixture.Requests.Count.Should().Be(count);
        var prompt = ai.Invocations.Single().Arguments;
        var instructions = Assert.IsType<string>(prompt[0]);
        var input = Assert.IsType<string>(prompt[1]);
        var format = Assert.IsType<JsonElement>(prompt[3]);
        (OptionsAiValidation.CountInputTokens(instructions, input) +
            OptionsAiValidation.CountInputTokens("", format.GetRawText())).Should().BeLessThanOrEqualTo(2372);
        input.Should().NotContain("alice").And.NotContain("synthetic-access").And.NotContain("NFO:");
        using var json = JsonDocument.Parse(input);
        var evidence = json.RootElement;
        evidence.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("index", "slot", "asOf", "basis",
            "anchorAt", "closeReturnsPct", "quarter", "membersAsOf", "growth", "pe", "trend", "chartOffsets",
            "oiOffsets", "vix", "mcx", "atm", "termIv", "targets");
        foreach (var target in evidence.GetProperty("targets").EnumerateArray())
            target.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo("role", "at", "sessions", "fundamentalPct", "factors");
        instructions.Should().NotContain("Prefer base");
        var failed = await service.RunAsync("alice", request with { RequestId = Guid.NewGuid() }, default);
        fixture.Requests.Count.Should().Be(count * 2);
        ai.Invocations.Count.Should().Be(2);
        failed.Error.Should().Contain("Could not reach Foundry").And.NotContain("private payload");
        failed.Market.Should().NotBeNull();
        failed.Prediction!.Source.Should().Be("calculated");
        failed.Prediction.Outlooks.Should().BeEquivalentTo(baseline);
        failed.Prediction.CalculatedOutlooks.Should().BeNull();
        (await history.ListAsync("alice", Index, "W1", default)).Should().ContainSingle();
        var saved = await db.IndexAnalysisRuns.AsNoTracking().SingleAsync(x => x.PredictionJson != null);
        saved.PredictionJson.Should().NotContain("synthetic").And.NotContain("spotObservedAt")
            .And.NotContain("\"premium\":").And.NotContain("\"targets\":").And.NotContain("\"candles\":")
            .And.NotContain("\"future5\":").And.NotContain("\"future15\":").And.NotContain("\"books\":");
        var rolled = await service.RunAsync("alice", request with { RequestId = Guid.NewGuid(), ExpectedExpiry = new(2026, 12, 15) }, default);
        rolled.Error.Should().Contain("rolled");
        rolled.Prediction.Should().BeNull();
        ai.Invocations.Count.Should().Be(2);
    }
}
