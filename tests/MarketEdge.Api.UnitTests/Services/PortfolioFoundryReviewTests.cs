using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Review = MarketEdge.Api.Services.PortfolioService.FoundryReview;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class PortfolioFoundryReviewTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly DateOnly Target = new(2026, 12, 21);
    private const string Snapshot = "completed-snapshot";
    private const string Endpoint = "https://example.openai.azure.com/openai/v1/responses";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static PortfolioModel Model() => new()
    {
        Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Version = 1, Enabled = true, Endpoint = Endpoint,
        Deployment = "gpt-5-mini", InputRate = 0.275m, OutputRate = 1.075m, ContextTokens = 64_000, OutputTokens = 4_096
    };

    [Fact]
    public void ChargesTheWholeEnvelopeAtSavedRatesAndIncludesBothOutputCaps()
    {
        using var http = new HttpClient(new Provider());
        var model = Model();
        var review = new Review(model, "test", 150_000, http);
        var format = JsonSerializer.SerializeToElement(new { type = "json_schema", schema = new { type = "object" } });
        var one = review.Bound("Compare these", "AAA, BBB", format, 1_024, 0)!;
        var two = review.Bound("Review", "AAA", format, 5_888, one.MaxMicroUsd)!;
        Assert.True(one.InputBound > review.Bound("Compare these", "AAA, BBB",
            JsonSerializer.SerializeToElement(new { }), 1_024, 0)!.InputBound);
        Assert.Equal(model.OutputTokens, two.OutputCap);
        var expected = decimal.Ceiling(one.InputBound * model.InputRate + one.OutputCap * model.OutputRate)
            + decimal.Ceiling(two.InputBound * model.InputRate + two.OutputCap * model.OutputRate);
        Assert.Equal(expected, one.MaxMicroUsd + two.MaxMicroUsd);
        Review Quote(int offset) => new(model, "test", (int)expected + offset, http);
        Assert.NotNull(Quote(0).Bound("Review", "AAA", format, 5_888, one.MaxMicroUsd));
        Assert.Null(Quote(-1).Bound("Review", "AAA", format, 5_888, one.MaxMicroUsd));
        model.ContextTokens = two.InputBound + two.OutputCap - 1;
        Assert.Null(Quote(0).Bound("Review", "AAA", format, 5_888, one.MaxMicroUsd));
        model.Deployment = "unsupported-tokenizer";
        Assert.Throws<PortfolioError>(() => Quote(0));
        model.Deployment = "gpt-4o";
        Assert.False(Quote(0).Bound("Review", "AAA", format, 100, 0)!.Body.ContainsKey("reasoning"));
        model.OutputRate = 0m;
        Assert.Throws<PortfolioError>(() => Quote(0));
    }

    [Fact]
    public void AstraBoundsUtf8InputBeforeLongContextPricing()
    {
        using var http = new HttpClient(new Provider());
        var model = Model();
        model.Deployment = "custom-astra";
        model.BaseModel = "gpt-6.3-astra";
        model.ContextTokens = 1_050_000;
        model.InputRate = 8;
        model.OutputRate = 40;
        var review = new Review(model, "test", 3_000_000, http);
        var format = JsonSerializer.SerializeToElement(new { type = "json_object" });
        Review.Call? Quote(string text) => review.Bound("Review", text, format, 2048, 0);
        var remaining = 272_000 - Quote("")!.InputBound;
        var atLimit = new string('a', remaining - 2) + "\u00e9";
        Assert.Equal(272_000, Quote(atLimit)!.InputBound);
        Assert.Null(Quote(atLimit + "a"));
    }

    [Fact]
    public async Task AstraUsesItsDeploymentAliasAndRespectsTheConfiguredReviewBudget()
    {
        using var run = new Scenario(2, 1)
        {
            Budget = 500_000, Deployment = "portfolio-astra", BaseModel = "gpt-6.3-astra",
            InputRate = 8, OutputRate = 40, OutputTokens = 2048
        };
        var result = await run.RunAsync();
        Assert.Equal(["NEW0", "NEW1"], result.Tickers);
        Assert.Equal(2, run.Inputs.Count);
        using var tooSmall = new Scenario(2, 1)
        {
            Budget = 150_000, Deployment = "gpt-6.3-astra", InputRate = 8, OutputRate = 40, OutputTokens = 2048
        };
        var error = await Assert.ThrowsAsync<PortfolioError>(tooSmall.RunAsync);
        Assert.Contains("budget", error.Message);
        Assert.Empty(tooSmall.Events);
    }

    [Fact]
    public async Task RanksTheEntireCompactScreenAndPreservesShortlistWhenOnlyOneChartFits()
    {
        using var run = new Scenario(237, pending: 1) { Oversize = "NEW1" };
        var request = await run.RunAsync();
        Assert.Equal(["reserve", "authorize", "paid", "usage", "authorize", "paid", "usage"], run.Events);
        Assert.Equal(Enumerable.Range(0, 10).Select(n => $"NEW{n}"), request.ShortlistedTickers!);
        Assert.Equal(["NEW0"], request.Tickers);
        var screen = run.Inputs[0];
        Assert.Equal(237, screen.GetProperty("rows").GetArrayLength());
        Assert.Equal("NEW236", screen.GetProperty("rows")[236][0].GetString());
        Assert.Equal(screen.GetProperty("columns").GetArrayLength(), screen.GetProperty("rows")[0].GetArrayLength());
        Assert.Equal("NEW0", Assert.Single(run.Inputs[1].GetProperty("candidates").EnumerateArray())
            .GetProperty("ticker").GetString());
        Assert.Single(request.Selection.Reviews);
    }

    [Fact]
    public async Task DeclinesBeforeReservationWhenTheFullScreenLeavesNoRoomForAReview()
    {
        using var run = new Scenario(2, 1) { Budget = 2_000 };
        var error = await Assert.ThrowsAsync<PortfolioError>(run.RunAsync);
        Assert.Contains("budget", error.Message);
        Assert.Empty(run.Events);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 3, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 3, 2)]
    public async Task EmptyRankingStillRequiresEveryPendingReview(int rows, int pending, int paid)
    {
        using var run = new Scenario(rows, pending) { Ranking = """{"finalists":[]}""" };
        var request = await run.RunAsync();
        Assert.Equal(paid, run.Inputs.Count);
        Assert.Equal(paid == 0 ? 0 : 1, run.Events.Count(e => e == "reserve"));
        Assert.Empty(request.Tickers);
        Assert.Empty(request.ShortlistedTickers!);
        Assert.Equal(pending, request.Selection.Reviews.Count);
        if (pending > 0) Assert.Equal(pending, run.Inputs[^1].GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public async Task PreservesAllPendingWhenEvenTheFirstNewChartDoesNotFitAndNeverTrimsPending()
    {
        using var run = new Scenario(2, 30) { Oversize = "NEW0" };
        var result = await run.RunAsync();
        Assert.Empty(result.Tickers);
        Assert.Equal(["NEW0", "NEW1"], result.ShortlistedTickers);
        Assert.Equal(30, run.Inputs[^1].GetProperty("pending").GetArrayLength());
        using var oversized = new Scenario(2, 1) { Oversize = "pending" };
        await Assert.ThrowsAsync<PortfolioError>(oversized.RunAsync);
        Assert.Empty(oversized.Inputs);
        using var none = new Scenario(2, 0) { Oversize = "NEW0" };
        await Assert.ThrowsAsync<PortfolioError>(none.RunAsync);
        Assert.Single(none.Inputs);
    }

    [Theory]
    [InlineData("""{"finalists":["NEW0","NEW0"]}""")]
    [InlineData("""{"finalists":["UNKNOWN"]}""")]
    [InlineData("""{"finalists":[],"finalists":["NEW0"]}""")]
    [InlineData("""{"finalists":["NEW0"],"price":1}""")]
    [InlineData("""{"finalists":["NEW0","NEW1","NEW2","NEW3","NEW4","NEW5","NEW6","NEW7","NEW8","NEW9","NEW10"]}""")]
    public async Task RejectsInvalidRankingsWithoutRetryOrReview(string reply)
    {
        using var run = new Scenario(11, 0) { Ranking = reply };
        await Assert.ThrowsAsync<PortfolioError>(run.RunAsync);
        Assert.Equal(["reserve", "authorize", "paid", "usage"], run.Events);
    }

    [Theory]
    [InlineData("replay", 0)]
    [InlineData("budget-change", 0)]
    [InlineData("stale-claim", 1)]
    [InlineData("unexpected-model", 1)]
    [InlineData("changed-model", 2)]
    [InlineData("incomplete", 1)]
    [InlineData("excess-usage", 1)]
    [InlineData("missing-review", 2)]
    public async Task StopsOnFailedAdmissionStaleClaimsAndInvalidResponses(string fault, int paid)
    {
        using var run = new Scenario(1, 1) { Fault = fault };
        await Assert.ThrowsAsync<PortfolioError>(run.RunAsync);
        Assert.Equal(paid, run.Inputs.Count);
        Assert.Equal(1, run.Events.Count(e => e == "reserve"));
    }

    [Fact]
    public async Task NeverRetriesAnUncertainSend()
    {
        using var run = new Scenario(1, 0) { Fault = "timeout" };
        await Assert.ThrowsAsync<HttpRequestException>(run.RunAsync);
        Assert.Equal(["reserve", "authorize", "paid"], run.Events);
    }

    private sealed class Scenario(int rows, int pending) : IDisposable
    {
        public string? Oversize { get; init; }
        public string? Ranking { get; init; }
        public string? Fault { get; init; }
        public int Budget { get; init; } = 100_000;
        public string Deployment { get; init; } = "gpt-5-mini";
        public string? BaseModel { get; init; }
        public decimal InputRate { get; init; } = 0.275m;
        public decimal OutputRate { get; init; } = 1.075m;
        public int OutputTokens { get; init; } = 4096;
        public List<string> Events { get; } = [];
        public List<JsonElement> Inputs { get; } = [];
        private readonly Provider provider = new();
        private HttpClient? http;
        private readonly WatchlistReviewDecision[] decisions = Enumerable.Range(0, pending)
            .Select(i => new WatchlistReviewDecision(Guid.NewGuid(), $"OLD{i}", "suspend", "Lost support.")).ToArray();

        public void Dispose() => http?.Dispose();

        public Task<SubmitWatchlistReview> RunAsync()
        {
            var model = Model();
            model.Deployment = Deployment;
            model.BaseModel = BaseModel;
            model.InputRate = InputRate;
            model.OutputRate = OutputRate;
            model.OutputTokens = OutputTokens;
            http = new HttpClient(provider);
            var planner = new Review(model, "test", Budget, http);
            model.Deployment = "changed";
            model.InputRate = 500;
            var names = Enumerable.Range(0, rows).Select(n => $"NEW{n}").ToArray();
            var screen = new
            {
                SnapshotId = Snapshot, PortfolioId = Id, Market = "us", TargetSession = Target, PrerequisitesReady = true,
                EligibleCount = rows, PendingCount = pending, PortfolioBrief = new { Cash = 1000m },
                Candidates = names.Select(ticker => new
                {
                    Ticker = ticker, Rs = 70, RsRank = 1, Quadrant = "leading", AdClassification = "buy", AdRatio = 2,
                    Stage2Class = "new", WeeksInStage2 = 1, TechnicalHit = true, FundamentalHit = false,
                    CompletedBarSession = Target.AddDays(-3), Ema10ExtensionPct = 4, PivotDistancePct = 2,
                    StopDistancePct = 5, RangeContraction = 0.9, RelVolume = 1.1
                })
            };

            Task<WatchlistBudgetPermit> Reserve(WatchlistBudgetRequest request)
            {
                Assert.Equal(new WatchlistBudgetRequest(Snapshot, Target), request);
                Events.Add("reserve");
                if (Fault == "replay") throw new PortfolioError(409, "Already reserved");
                return Task.FromResult(new WatchlistBudgetPermit(Id, Snapshot, Target, true,
                    Fault == "budget-change" ? 150_000 : Budget));
            }

            Task<object> Context(PlanningFinalistsRequest request) => Task.FromResult<object>(new
            {
                SnapshotId = Snapshot, PortfolioId = Id, TargetSession = Target, PrerequisitesReady = true,
                Pending = decisions.Select(d => new { d.WatchItemId, d.Ticker, Evidence = Evidence("pending") }),
                Candidates = request.Tickers!.Select(t => new { Ticker = t, Chart = Evidence(t) })
            });

            string Evidence(string name) => Oversize == name ? new string('x', 500_001) : "evidence";

            Task Authorize()
            {
                if (Fault == "stale-claim" && Inputs.Count == 1) throw new PortfolioError(409, "Stale");
                Events.Add("authorize");
                return Task.CompletedTask;
            }

            Task Record(AiInferenceUsage usage)
            {
                Assert.Equal(new AiInferenceUsage(120, 80, 20), usage);
                Events.Add("usage");
                return Task.CompletedTask;
            }

            provider.Reply = body =>
            {
                Assert.Equal(Deployment, body.GetProperty("model").GetString());
                Events.Add("paid");
                Inputs.Add(JsonSerializer.Deserialize<JsonElement>(body.GetProperty("input").GetString()!));
                if (Fault == "timeout") throw new HttpRequestException();
                var ranking = body.GetProperty("text").GetProperty("format").GetProperty("name").GetString() == "watchlist_shortlist";
                var reply = ranking ? Ranking ?? JsonSerializer.Serialize(new { finalists = names.Take(10) })
                    : JsonSerializer.Serialize(new WatchlistReviewSelection(Snapshot, Id, Target, [],
                        Fault == "missing-review" ? [] : decisions, []), Web);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        model = Fault == "unexpected-model" ? "different"
                            : Fault == "changed-model" && !ranking ? "gpt-5-mini-2026-02-01" : (BaseModel ?? Deployment) + "-2026-01-01",
                        status = Fault == "incomplete" ? "incomplete" : "completed",
                        usage = new { input_tokens = Fault == "excess-usage" ? 200_000 : 120,
                            output_tokens = 80, input_tokens_details = new { cached_tokens = 20 } },
                        output = new[] { new { type = "message", role = "assistant", status = "completed",
                            content = new[] { new { type = "output_text", text = reply } } } }
                    })
                };
            };
            return planner.SelectAsync(Id, Target, screen, Reserve, Context, Authorize, Record, default);
        }
    }

    private sealed class Provider : HttpMessageHandler
    {
        public Func<JsonElement, HttpResponseMessage>? Reply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("test", Assert.Single(request.Headers.GetValues("api-key")));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.False(body.TryGetProperty("tools", out _));
            Assert.Equal("disabled", body.GetProperty("truncation").GetString());
            return Reply!(body);
        }
    }
}
