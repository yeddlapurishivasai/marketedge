using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketEdge.Api.E2ETests;

public sealed class SwingPortfolioPaperFlowSqlTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void SettingsAcceptLegacyPayloadWithoutExposingAnEntryFlag()
    {
        var current = new PortfolioSettingsRequest("Swing", "Preferences", "fixture", 7);
        var legacy = JsonSerializer.Deserialize<PortfolioSettingsRequest>(
            """{"name":"Swing","instructions":"Preferences","modelAlias":"fixture","revision":7,"enabled":false}""", WebJson);
        Assert.Equal(current, legacy);
        Assert.False(Json(current).TryGetProperty("enabled", out _));
    }

    [Theory]
    [InlineData("india", "us")]
    [InlineData("us", "india")]
    public async Task WatchlistInstructionsUseOnlyTheBoundMarketSkillAndSharedSelectionRules(string market, string otherMarket)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Ai");
        var skill = await File.ReadAllTextAsync(Path.Combine(root, $"{market}-swing-watchlist", "SKILL.md"));
        var rules = await File.ReadAllTextAsync(Path.Combine(root, "long-swing-selection.md"));
        var instructions = await PortfolioService.ReadWatchlistInstructionsAsync(market, default);
        Assert.Equal($"{skill.TrimEnd()}\n\n{rules.TrimEnd()}", instructions);
        Assert.Contains($"marketedge_{market}_paper__paper_get_context", instructions);
        Assert.DoesNotContain($"marketedge_{otherMarket}_paper__", instructions);
    }

    [Fact]
    public void WatchlistShortlistPreservesCompleteRowsWithinModelBudget()
    {
        var date = new DateOnly(2024, 1, 4);
        SwingPortfolioCandidate Candidate(string ticker, decimal score, string trigger) => new(
            ticker, ticker, "Test", new(1, "2023-W52", null, null, score, null, null),
            null, null, null, null, null,
            Enumerable.Range(0, 60).Select(i => new object?[] { date.AddDays(i - 59), 91.271m, 112.098m, 86.755m, 99.114m, 115842364 }).ToArray(),
            new Dictionary<string, decimal>(), [],
            [new(1, 2, date, "NSE_SETUP", null, null, null, null, null, trigger, null, null, null)],
            null, [], [], null, []);

        var candidates = Enumerable.Range(1, 150)
            .Select(i => Candidate($"TEST{i:D3}", 151 - i, """{"signal":"watch"}"""))
            .Append(Candidate("OVERSIZE", 999, string.Concat(Enumerable.Repeat("1234567890-", 9000))))
            .ToArray();
        var shortlist = PortfolioService.BuildPlanningShortlist(new("india", date, true, candidates, []));
        Assert.Equal(151, shortlist.AvailableCount);
        Assert.InRange(shortlist.Rows.Count, 1, 149);
        Assert.DoesNotContain("OVERSIZE", shortlist.Candidates.Keys);
        Assert.Equal("TEST001", shortlist.Candidates.Keys.First());
        var json = JsonSerializer.SerializeToElement(shortlist.Rows, WebJson);
        Assert.Equal(shortlist.Candidates.Keys, json.EnumerateArray().Select(row => row.GetProperty("ticker").GetString()));
        Assert.All(json.EnumerateArray(), row => Assert.Equal(60, row.GetProperty("dailyCandles").GetArrayLength()));
        var tokenizer = Microsoft.ML.Tokenizers.TiktokenTokenizer.CreateForEncoding("o200k_base");
        Assert.InRange(tokenizer.CountTokens(json.GetRawText()), 1, 18_000);
    }

    [PortfolioSqlFact]
    public async Task AvailableSessionDataPublishesPlanAndScheduledTickFillsOnlyInBand()
    {
        var handoff = Environment.GetEnvironmentVariable("MARKETEDGE_ZEROCLAW_SQL_HANDOFF");
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: handoff is not null);
        await fixture.SeedAsync();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        Guid portfolioId;

        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            var created = await service.CreateAsync(owner,
                new("Synthetic Swing", "india", 1000m, "Fixture instructions.", "fixture-model"), default);
            portfolioId = created.Id;
            Assert.False(Json(created).TryGetProperty("enabled", out _));

            var evidence = new SwingPortfolioContextService(db);
            var denied = await Assert.ThrowsAsync<PortfolioError>(() =>
                service.PlanningContextAsync(planner, portfolioId, evidence, default));
            Assert.Equal(404, denied.Status);

            // Fixture rows use random principals. No cloud identity, provider, or grant provisioning.
            db.AddRange(new PortfolioGrant(portfolioId, planner.PrincipalId, true, false),
                new PortfolioGrant(portfolioId, executor.PrincipalId, false, true));
            await db.SaveChangesAsync();
            Assert.False(await db.Set<PortfolioPlan>().AnyAsync(x => x.PortfolioId == portfolioId));
        }

        Guid planId;
        int revision;
        string? digest;
        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            var evidence = new SwingPortfolioContextService(db);
            var afterHours = fixture.Clock.Now;
            fixture.Clock.Now = new DateTimeOffset(2024, 1, 4, 9, 0, 0, TimeSpan.Zero);
            var intraday = Json(await service.PlanningContextAsync(planner, portfolioId, evidence, default));
            Assert.True(intraday.GetProperty("prerequisitesReady").GetBoolean());
            Assert.Equal(SwingPortfolioPaperFlowFixture.AsOf,
                intraday.GetProperty("asOfSession").Deserialize<DateOnly>());
            Assert.Equal(SwingPortfolioPaperFlowFixture.Target,
                intraday.GetProperty("session").GetProperty("date").Deserialize<DateOnly>());
            Assert.Contains("provisional", intraday.GetProperty("skillPrompt").GetString());
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.PlanningContextAsync(planner, portfolioId, evidence, default, SwingPortfolioPaperFlowFixture.AsOf))).Status);
            Assert.Equal(0, intraday.GetProperty("candidates").GetArrayLength());
            var early = new PortfolioSelectionRequest(intraday.GetProperty("snapshotId").GetString(), portfolioId,
                SwingPortfolioPaperFlowFixture.Target, []);
            var provisional = await service.SubmitPlanAsync(planner, portfolioId, early, evidence, default);
            Assert.True(provisional.Created);
            var retry = await service.SubmitPlanAsync(planner, portfolioId, early, evidence, default);
            Assert.False(retry.Created);
            Assert.Empty(retry.Tickers);
            Assert.Equal(provisional.PlanId, retry.PlanId);

            fixture.Clock.Now = afterHours;
            var context = Json(await service.PlanningContextAsync(planner, portfolioId, evidence, default));
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.SubmitPlanAsync(planner, portfolioId, early, evidence, default))).Status);
            Assert.True(context.GetProperty("prerequisitesReady").GetBoolean());
            Assert.Equal(SwingPortfolioPaperFlowFixture.AsOf,
                context.GetProperty("asOfSession").Deserialize<DateOnly>());
            Assert.Equal(SwingPortfolioPaperFlowFixture.Target,
                context.GetProperty("session").GetProperty("date").Deserialize<DateOnly>());
            var candidates = context.GetProperty("candidates").EnumerateArray().ToArray();
            Assert.Equal(["PAPERBUY", "PAPERSKIP"], candidates.Select(candidate => candidate.GetProperty("ticker").GetString()));
            Assert.True(candidates[0].GetProperty("technicalHit").GetBoolean());
            Assert.True(candidates[1].GetProperty("fundamentalHit").GetBoolean());
            Assert.False(candidates[1].GetProperty("technicalHit").GetBoolean());
            digest = candidates[0].GetProperty("technical").GetProperty("sourceDigest").GetString();
            Assert.False(string.IsNullOrEmpty(digest));
            var picks = candidates.Select(candidate =>
            {
                Assert.Equal("2023-W52", candidate.GetProperty("technical").GetProperty("stage2").GetProperty("weekNumber").GetString());
                var candles = candidate.GetProperty("dailyCandles");
                Assert.Equal(60, candles.GetArrayLength());
                Assert.Equal(SwingPortfolioPaperFlowFixture.AsOf, candles[59][0].Deserialize<DateOnly>());
                Assert.Equal(100m, candidate.GetProperty("movingAverages").GetProperty("sma200").GetDecimal());
                Assert.Equal(digest, candidate.GetProperty("technical").GetProperty("sourceDigest").GetString());
                var stop = Assert.Single(candidate.GetProperty("confirmedSwingLows").EnumerateObject());
                Assert.Equal(95m, stop.Value.GetDecimal());
                return new PortfolioPick(candidate.GetProperty("ticker").GetString(), 80m,
                    "Synthetic fixture selection.", 100m, 102m, stop.Name, 100);
            }).ToArray();

            var detail = Json(await service.DetailAsync(owner, portfolioId, default));
            Assert.False(detail.TryGetProperty("watchlistRunPrompt", out _));
            var selection = handoff is null
                ? new PortfolioSelectionRequest(context.GetProperty("snapshotId").GetString(), portfolioId,
                    SwingPortfolioPaperFlowFixture.Target, picks)
                : await RunZeroClawAsync(handoff, context);
            var expectedInstructions = await PortfolioService.ReadWatchlistInstructionsAsync("india", default);
            var foundry = new WatchlistModel((instructions, payload) =>
            {
                Assert.Equal(expectedInstructions, instructions);
                using var requestContext = JsonDocument.Parse(payload);
                var input = requestContext.RootElement;
                Assert.Equal(context.GetProperty("skillPrompt").GetString(), input.GetProperty("skillPrompt").GetString());
                Assert.Contains("Fixture instructions.", input.GetProperty("skillPrompt").GetString());
                Assert.Equal(context.GetProperty("snapshotId").GetString(), input.GetProperty("snapshotId").GetString());
                return JsonSerializer.Serialize(selection, WebJson);
            });
            var nonOwner = await Assert.ThrowsAsync<PortfolioError>(() =>
                service.RunWatchlistAsync(planner, portfolioId, evidence, foundry, NullLogger<PortfolioService>.Instance, default));
            Assert.Equal(404, nonOwner.Status);
            Assert.Equal(0, foundry.Calls);
            var failure = await Assert.ThrowsAsync<PortfolioError>(() => service.RunWatchlistAsync(owner, portfolioId, evidence,
                new WatchlistModel((_, _) => """{"watchlist":[]}"""), NullLogger<PortfolioService>.Instance, default));
            Assert.Equal(502, failure.Status);
            Assert.Equal(provisional.PlanId, (await db.Set<PortfolioPlan>().AsNoTracking()
                .SingleAsync(row => row.PortfolioId == portfolioId && row.Active)).Id);
            var manual = await service.RunWatchlistAsync(owner, portfolioId, evidence, foundry, NullLogger<PortfolioService>.Instance, default);
            Assert.True(manual.Created);
            Assert.NotEqual(provisional.PlanId, manual.PlanId);
            Assert.Equal(2, manual.Count);
            Assert.Equal(SwingPortfolioPaperFlowFixture.Target, manual.TargetSession);
            Assert.Equal(1, foundry.Calls);
            Assert.False(await db.Set<PortfolioPosition>().AnyAsync(row => row.PortfolioId == portfolioId));
            var already = await service.RunWatchlistAsync(owner, portfolioId, evidence, foundry, NullLogger<PortfolioService>.Instance, default);
            Assert.False(already.Created);
            Assert.Equal(manual.PlanId, already.PlanId);
            Assert.Equal(1, foundry.Calls);
            context = Json(await service.PlanningContextAsync(planner, portfolioId, evidence, default));
            Assert.Equal(manual.PlanId, context.GetProperty("acceptedPlan").GetProperty("planId").GetGuid());
            Assert.False(context.TryGetProperty("candidates", out _));
            var denied = await Assert.ThrowsAsync<PortfolioError>(() =>
                service.SubmitPlanAsync(executor, portfolioId, selection, evidence, default));
            Assert.Equal(404, denied.Status);
            fixture.Clock.Now = afterHours.AddMinutes(1); // The clock moved; the underlying evidence did not.
            var published = Json(await service.SubmitPlanAsync(planner, portfolioId, selection, evidence, default));
            Assert.Equal(2, published.GetProperty("count").GetInt32());
            Assert.False(published.GetProperty("created").GetBoolean());
            Assert.Equal(manual.Revision, published.GetProperty("revision").GetInt32());
            Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == portfolioId && a.Kind == "plan_published"));
            planId = published.GetProperty("planId").GetGuid();
            revision = published.GetProperty("revision").GetInt32();

            var removalOwner = owner with { PrincipalId = Guid.NewGuid() };
            var other = await service.CreateAsync(removalOwner, new("Removal fixture", "india", 1000m, null, "fixture"), default);
            await service.SetGrantAsync(removalOwner, other.Id, planner.PrincipalId, new(true, false), default);
            async Task<PortfolioSelectionRequest> ForOther()
            {
                var fresh = Json(await service.PlanningContextAsync(planner, other.Id, evidence, default));
                return new(fresh.GetProperty("snapshotId").GetString(), other.Id, manual.TargetSession, [picks[0]]);
            }
            var original = await ForOther();
            var receipt = await service.SubmitPlanAsync(planner, other.Id, original, evidence, default);
            var item = await db.Set<PortfolioWatchItem>().SingleAsync(i => i.PlanId == receipt.PlanId);
            await service.RemoveItemAsync(removalOwner, other.Id, item.Id, default);
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.SubmitPlanAsync(planner, other.Id, original, evidence, default))).Status);
            var replay = await service.SubmitPlanAsync(planner, other.Id, await ForOther(), evidence, default);
            Assert.False(replay.Created);
            Assert.Equal(receipt.PlanId, replay.PlanId);
            Assert.Equal(["PAPERBUY"], replay.Tickers);
            Assert.Equal("removed", (await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(i => i.Id == item.Id)).Status);
            await service.SettingsAsync(removalOwner, other.Id, new("Removal fixture", "New preferences", "fixture", replay.Revision), default);
            var reselect = await ForOther();
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.SubmitPlanAsync(planner, other.Id, reselect, evidence, default))).Status);
            Assert.Equal(1, await db.Set<PortfolioActivity>().CountAsync(a => a.PortfolioId == other.Id && a.Kind == "plan_published"));
        }

        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        var observedAt = fixture.Clock.Now;
        var tick = new PortfolioTickRequest(Guid.NewGuid(), revision, "morning",
            [new("PAPERBUY", 101m, observedAt, "zerodha"), new("PAPERSKIP", 103m, observedAt, "zerodha")], null);
        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            var plan = await db.Set<PortfolioPlan>().SingleAsync(row => row.PortfolioId == portfolioId && row.Active);
            Assert.Equal(planId, plan.Id);
            Assert.Equal(2, await db.Set<PortfolioWatchItem>().CountAsync(row => row.PlanId == planId && row.Status == "active"));

            Assert.False(await db.Set<PortfolioFill>().AnyAsync(row => row.PortfolioId == portfolioId));
            var state = Json(await service.AgentStateAsync(executor, portfolioId, default));
            Assert.False(state.GetProperty("portfolio").TryGetProperty("enabled", out _));
            Assert.Equal("risk_on", state.GetProperty("regime").GetString());
            Assert.True(state.GetProperty("regimeCurrentForSession").GetBoolean());
            var evidence = new SwingPortfolioContextService(db);
            var result = Json(await service.ExecuteTickAsync(executor, portfolioId, tick, false, evidence, default));
            Assert.Equal("processed", result.GetProperty("status").GetString());
            Assert.Equal(tick.RequestId, result.GetProperty("runId").GetGuid());
            var actions = result.GetProperty("actions").EnumerateArray().ToArray();
            Assert.Contains(actions, a => a.GetProperty("kind").GetString() == "entry" && a.GetProperty("ticker").GetString() == "PAPERBUY");
            Assert.Contains(actions, a => a.GetProperty("reason").GetString() == "outside_entry_band" && a.GetProperty("ticker").GetString() == "PAPERSKIP");
        }

        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db, fixture.Clock);
            var result = Json(await service.ExecuteTickAsync(executor, portfolioId,
                tick with { Slot = "intraday", RequestId = Guid.NewGuid(), WindowStart = observedAt }, false,
                new SwingPortfolioContextService(db), default));
            Assert.Equal("already_processed", result.GetProperty("status").GetString());
            Assert.Equal(tick.RequestId, result.GetProperty("runId").GetGuid());
            var plan = await db.Set<PortfolioPlan>().SingleAsync(row => row.Id == planId);
            Assert.Equal(digest, plan.SourceDigest);
            var selections = db.Set<PortfolioPlanSelection>().Where(row => row.PlanId == planId);
            Assert.Equal(2, await selections.CountAsync());
            if (handoff is not null)
                Assert.Equal(2, await selections.CountAsync(row => row.Reason == "Selected by the offline model fixture."));
            var position = await db.Set<PortfolioPosition>().SingleAsync(row => row.PortfolioId == portfolioId);
            Assert.Equal("PAPERBUY", position.Ticker);
            Assert.Equal(95m, position.InitialStop);
            Assert.Equal(95m, position.CurrentStop);
            Assert.Equal(3, position.Quantity);
            Assert.Equal(303.303m, position.EntryCost);
            Assert.Equal(18.588m, position.InitialRiskAmount);
            Assert.Equal(position.InitialRiskAmount, position.OpenRiskAmount);
            var fill = await db.Set<PortfolioFill>().SingleAsync(row => row.PortfolioId == portfolioId);
            Assert.Equal(tick.RequestId, fill.RequestId);
            Assert.Equal(position.Id, fill.PositionId);
            Assert.Equal("buy", fill.Side);
            Assert.Equal(101m, fill.Price);
            Assert.Equal(0.303m, fill.Fee);
            Assert.Equal(observedAt, fill.ObservedAt);
            var entry = await db.Set<PortfolioCashEntry>().SingleAsync(row => row.PortfolioId == portfolioId && row.Kind == "entry");
            Assert.Equal(-303.303m, entry.Amount);
            var portfolio = Assert.Single(await service.ListAsync(owner, default));
            Assert.Equal(696.697m, portfolio.Cash);
            Assert.Equal(position.OpenRiskAmount, portfolio.TotalOpenRiskAmount);
            Assert.Equal(1, await db.Set<PortfolioTick>().CountAsync(row => row.PortfolioId == portfolioId));
            var watchlist = await db.Set<PortfolioWatchItem>().Where(row => row.PlanId == planId).OrderBy(row => row.Rank).ToArrayAsync();
            Assert.Equal(["converted", "active"], watchlist.Select(row => row.Status));
            var skip = await db.Set<PortfolioActivity>().SingleAsync(row => row.PortfolioId == portfolioId && row.Kind == "entry_skipped");
            Assert.Equal("PAPERSKIP: outside planned entry band.", skip.Detail);

            var other = await service.CreateAsync(owner,
                new("Future strategy", "india", 1000m, "Fixture instructions.", "fixture-model"), default);
            var futureStrategy = await db.Set<PaperPortfolio>().SingleAsync(row => row.Id == other.Id);
            futureStrategy.Strategy = "long_intraday";
            db.Add(new PortfolioGrant(other.Id, planner.PrincipalId, true, false));
            db.Add(new PortfolioGrant(other.Id, executor.PrincipalId, false, true));
            await db.SaveChangesAsync();
            var contextSource = new SwingPortfolioContextService(db);
            var unsupported = await Assert.ThrowsAsync<PortfolioError>(() =>
                service.PlanningContextAsync(planner, other.Id, contextSource, default));
            Assert.Equal(409, unsupported.Status);
            Assert.Contains("only for Long Swing", unsupported.Message);

            var stateError = await Assert.ThrowsAsync<PortfolioError>(() => service.AgentStateAsync(executor, other.Id, default));
            Assert.Equal(409, stateError.Status);
            var tickError = await Assert.ThrowsAsync<PortfolioError>(() => service.ExecuteTickAsync(executor, other.Id,
                tick with { Revision = other.Revision }, false, contextSource, default));
            Assert.Equal(409, tickError.Status);
            Assert.Contains("Long Swing", tickError.Message);
            Assert.False(await db.Set<PortfolioTick>().AnyAsync(row => row.PortfolioId == other.Id));

            await service.ArchiveAsync(owner, other.Id, default);
            var archived = await Assert.ThrowsAsync<PortfolioError>(() =>
                service.PlanningContextAsync(planner, other.Id, contextSource, default));
            Assert.Equal(409, archived.Status);
            Assert.Equal("Portfolio is archived.", archived.Message);
        }
    }

    private static async Task<PortfolioSelectionRequest> RunZeroClawAsync(string script, JsonElement context)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", script, "-SqlFixtureContext" })
            start.ArgumentList.Add(argument);

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the ZeroClaw handoff.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await child.StandardInput.WriteAsync(context.GetRawText().AsMemory(), timeout.Token);
            child.StandardInput.Close();
            await child.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            throw new TimeoutException("Timed out waiting for the local ZeroClaw handoff.");
        }

        var reply = await output;
        var diagnostics = await errors;
        Assert.True(child.ExitCode == 0, $"ZeroClaw handoff exited {child.ExitCode}:\n{diagnostics}\n{reply}");
        return JsonSerializer.Deserialize<PortfolioSelectionRequest>(reply, WebJson)
            ?? throw new InvalidOperationException("ZeroClaw returned no portfolio selection.");
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, WebJson);

    private sealed class WatchlistModel(Func<string, string, string> reply) : IAzureAiFoundryClient
    {
        public int Calls { get; private set; }

        public Task<FoundryResponse> CreateResponseAsync(string instructions, string input, bool enableWebSearch,
            int maxOutputTokens, CancellationToken cancellationToken = default)
        {
            Assert.False(enableWebSearch);
            Calls++;
            return Task.FromResult(new FoundryResponse(reply(instructions, input), new AiInferenceUsage(0, 0, 0)));
        }
    }
}
