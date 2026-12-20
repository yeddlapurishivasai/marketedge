using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    internal async Task RunFoundryReviewAsync(PortfolioActor actor, Guid id, PortfolioModel model, string key,
        int budgetMicroUsd, HttpClient http, SwingPortfolioContextService source, CancellationToken ct)
    {
        if (actor.Worker is not { Kind: "review" } claim || actor.WatchlistRunId != claim.JobId
            || id != claim.PortfolioId || model.TenantId != actor.TenantId || model.Id != claim.ModelId
            || model.Version != claim.ModelVersion || budgetMicroUsd != claim.BudgetMicroUsd)
            throw Missing();
        var planner = new FoundryReview(model, key, budgetMicroUsd, http);
        var reconciled = await ReconcilePlanningWatchlistAsync(actor, id, ct);
        if (reconciled.TargetSession != claim.Session) throw Conflict("Watchlist target session changed.");
        var screen = await NightlyReviewScreenAsync(actor, id, source, ct);

        async Task AuthorizeCallAsync()
        {
            var row = await db.Set<PaperPortfolio>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.TenantId == actor.TenantId && p.Id == id, ct) ?? throw Missing();
            RequireNightlyActor(row, actor);
            if (row.Revision != reconciled.Revision) throw Conflict("Portfolio changed during watchlist review.");
            await AuthorizeAsync(row, actor, "plan", ct);
        }

        var request = await planner.SelectAsync(id, reconciled.TargetSession, screen,
            reserve => ReserveNightlyReviewAsync(actor, id, reserve, source, ct),
            finalists => NightlyReviewContextAsync(actor, id, finalists, source, ct),
            AuthorizeCallAsync, usage => RecordWorkerUsageAsync(actor, usage, ct), ct);
        await SubmitNightlyReviewAsync(actor, id, request, source, ct);
    }

    internal sealed partial class FoundryReview
    {
        private readonly AzureAiFoundryClient client;
        private readonly decimal inputRate, outputRate;
        private readonly int contextTokens, outputTokens, budget;
        private readonly bool astra;

        internal FoundryReview(PortfolioModel model, string key, int budgetMicroUsd, HttpClient http)
        {
            static bool ValidRate(decimal rate) => rate is > 0 and < 1_000_000_000_000m && decimal.Round(rate, 6) == rate;
            if (!model.Enabled || model.Provider != "azure_foundry" || model.Version < 1
                || !ValidRate(model.InputRate) || !ValidRate(model.OutputRate)
                || model.OutputTokens < 16 || model.ContextTokens <= model.OutputTokens || budgetMicroUsd <= 0)
                throw Conflict("A compatible enabled Foundry model, positive token pricing, limits and budget are required.");
            client = AzureAiFoundryClient.ForPortfolio(http, model.Endpoint, model.Deployment, key, model.BaseModel);
            astra = PortfolioFoundryEndpoint.IsAstra(model.BaseModel ?? model.Deployment);
            inputRate = model.InputRate;
            outputRate = model.OutputRate;
            contextTokens = model.ContextTokens;
            outputTokens = model.OutputTokens;
            budget = budgetMicroUsd;
        }

        internal sealed record Call(JsonObject Body, int InputBound, int OutputCap, decimal MaxMicroUsd);
        internal Task<FoundryResponse> ReviewCandidateAsync(Call call, CancellationToken ct) =>
            client.CreatePortfolioResponseAsync(call.Body, ct);
        private sealed record Ranking(string[] Finalists);

        internal Call? Bound(string instructions, string input, JsonElement format, int outputCap, decimal previous)
        {
            var cap = Math.Min(outputTokens, outputCap);
            var body = client.PortfolioEnvelope(cap, format);
            var framing = JsonSerializer.SerializeToUtf8Bytes(body).Length;
            var bytes = Encoding.UTF8.GetByteCount(input) + Encoding.UTF8.GetByteCount(instructions);
            if (bytes + framing > MaxPromptBytes) return null;
            // Astra has no verified local tokenizer mapping. Bound its text by UTF-8 bytes
            // and stay in the short-context pricing tier covered by the saved rates.
            var textTokens = astra ? bytes :
                PlanningTokenizer.Value.CountTokens(instructions) + PlanningTokenizer.Value.CountTokens(input);
            var tokens = textTokens + framing + 1_024;
            if (astra && tokens > 272_000) return null;
            if (tokens + cap > contextTokens) return null;
            // USD per million tokens is also micro-USD per token. Never depend on a cache hit.
            var ceiling = decimal.Ceiling(tokens * inputRate + cap * outputRate);
            if (previous + ceiling > budget) return null;
            body["instructions"] = instructions;
            body["input"] = input;
            return new(body, tokens, cap, ceiling);
        }

        internal async Task<SubmitWatchlistReview> SelectAsync(Guid id, DateOnly target, object sourceScreen,
            Func<WatchlistBudgetRequest, Task<WatchlistBudgetPermit>> reserve,
            Func<PlanningFinalistsRequest, Task<object>> context, Func<Task> authorize,
            Func<AiInferenceUsage, Task> recordUsage, CancellationToken ct)
        {
            var screen = JsonSerializer.SerializeToElement(sourceScreen, PlanningJson);
            var snapshot = screen.GetProperty("snapshotId").GetString();
            var pending = screen.GetProperty("pendingCount").GetInt32();
            var rows = screen.GetProperty("candidates");
            if (string.IsNullOrEmpty(snapshot) || screen.GetProperty("portfolioId").GetGuid() != id
                || screen.GetProperty("targetSession").Deserialize<DateOnly>() != target || !screen.GetProperty("prerequisitesReady").GetBoolean()
                || pending is < 0 or > MaxWatchlist || screen.GetProperty("eligibleCount").GetInt32() != rows.GetArrayLength())
                throw Conflict("Incomplete or stale watchlist screen.");

            async Task<string> InferAsync(Call call)
            {
                await authorize();
                var response = await client.CreatePortfolioResponseAsync(call.Body, ct);
                var usage = response.Usage;
                if (usage.InputTokens <= 0 || usage.InputTokens > call.InputBound || usage.OutputTokens <= 0
                    || usage.OutputTokens > call.OutputCap || usage.CachedInputTokens < 0 || usage.CachedInputTokens > usage.InputTokens)
                    throw Conflict("Foundry usage is outside the reserved token bounds. No paid retry.");
                await recordUsage(usage);
                return response.OutputText;
            }

            var universe = new HashSet<string>(StringComparer.Ordinal);
            var first = rows.GetArrayLength() == 0 ? null : ScreenCall(screen, rows, universe);
            var firstCost = first?.MaxMicroUsd ?? 0;
            if (first is not null || pending > 0)
            {
                if (Bound(ReviewInstructions, "", ReviewFormat, ReviewOutput, firstCost) is null)
                    throw Conflict("The complete screen leaves insufficient review budget or context.");
                var permit = await reserve(new(snapshot, target));
                if (permit != new WatchlistBudgetPermit(id, snapshot, target, true, budget))
                    throw Conflict("Foundry review reservation or portfolio budget changed. No paid retry.");
            }

            async Task<(Call Call, int Count)> ChartCallAsync(string[] tickers)
            {
                var detail = JsonSerializer.SerializeToNode(await context(new(snapshot, tickers)), PlanningJson)!.AsObject();
                var candidates = detail["candidates"]!.AsArray();
                if (detail["snapshotId"]!.GetValue<string>() != snapshot || detail["portfolioId"]!.GetValue<Guid>() != id
                    || detail["targetSession"]!.Deserialize<DateOnly>() != target || !detail["prerequisitesReady"]!.GetValue<bool>()
                    || detail["pending"]!.AsArray().Count != pending
                    || !candidates.Select(c => c!["ticker"]!.GetValue<string>()).SequenceEqual(tickers, StringComparer.Ordinal))
                    throw Conflict("Review context does not match the screening snapshot.");
                // Only drop whole trailing new charts. Never trim or drop any pending evidence.
                while (pending > 0 || candidates.Count > 0)
                {
                    var call = Bound(ReviewInstructions, detail.ToJsonString(PlanningJson), ReviewFormat, ReviewOutput, firstCost);
                    if (call is not null) return (call, candidates.Count);
                    if (candidates.Count == 0) break;
                    candidates.RemoveAt(candidates.Count - 1);
                }
                throw Conflict(pending > 0
                    ? "All pending review evidence must fit the portfolio budget and context. No partial review."
                    : "No complete finalist chart fits the remaining budget and context.");
            }

            // Check mandatory evidence before spending anything on the optional new ranking.
            if (pending > 0 && first is not null) await ChartCallAsync([]);
            string[] shortlist = [];
            if (first is not null)
            {
                shortlist = Parse<Ranking>(await InferAsync(first)).Finalists;
                if (!ValidateFinalistTickers(shortlist).IsSubsetOf(universe))
                    throw Invalid("Foundry ranked a ticker outside the eligible screen.");
            }
            if (shortlist.Length == 0 && pending == 0)
                return new(snapshot, [], new(snapshot, id, target, [], [], []), []);

            var (review, count) = await ChartCallAsync(shortlist);
            var selection = Parse<WatchlistReviewSelection>(await InferAsync(review));
            if (selection.SnapshotId != snapshot || selection.PortfolioId != id || selection.TargetSession != target
                || selection.Reviews?.Count != pending || selection.Priority is null || selection.Watchlist is null
                || selection.Watchlist.Any(p => p is null)
                || !selection.Watchlist.SequenceEqual(selection.Watchlist.OrderByDescending(p => p.Confidence)))
                throw Invalid("Foundry returned an incomplete, stale or incorrectly ranked review.");
            return new(snapshot, shortlist[..count], selection, shortlist);
        }

        private Call ScreenCall(JsonElement screen, JsonElement rows, HashSet<string> universe)
        {
            var packed = new List<JsonElement[]>();
            foreach (var row in rows.EnumerateArray())
            {
                var ticker = row.GetProperty("ticker").GetString();
                if (!ValidTicker(ticker) || !universe.Add(ticker!)
                    || !row.GetProperty("technicalHit").GetBoolean() && !row.GetProperty("fundamentalHit").GetBoolean())
                    throw Conflict("Invalid or duplicate watchlist screening row.");
                packed.Add(Columns.Select(row.GetProperty).ToArray());
            }
            var input = JsonSerializer.Serialize(new
            {
                Market = screen.GetProperty("market"), TargetSession = screen.GetProperty("targetSession"),
                PortfolioBrief = screen.GetProperty("portfolioBrief"), Columns, Rows = packed
            }, PlanningJson);
            return Bound(ScreenInstructions, input, ScreenFormat, 1_024, 0)
                ?? throw Conflict("The full eligible screen exceeds the portfolio budget or model context.");
        }

        private static readonly JsonSerializerOptions ReplyJson = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers = { info =>
                {
                    foreach (var property in info.Properties)
                        property.IsRequired = property.Name != "replacement";
                } }
            }
        };

        private static T Parse<T>(string text) where T : class
        {
            static void CheckUniqueKeys(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Array)
                    foreach (var item in value.EnumerateArray()) CheckUniqueKeys(item);
                if (value.ValueKind != JsonValueKind.Object) return;
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!keys.Add(property.Name)) throw new JsonException();
                    CheckUniqueKeys(property.Value);
                }
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                CheckUniqueKeys(document.RootElement);
                return document.RootElement.Deserialize<T>(ReplyJson) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw Invalid("Foundry did not return a complete watchlist decision in the required JSON format.");
            }
        }
    }
}
