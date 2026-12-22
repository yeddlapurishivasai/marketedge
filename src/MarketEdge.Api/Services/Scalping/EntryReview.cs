using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private static readonly Lazy<string> NiftyProfile = new(() => ReadNiftyProfile("NSE-R1"));
    private static readonly Lazy<string> NiftyFloorProfile = new(() => ReadNiftyProfile("NSE-R2"));
    private static readonly Lazy<string> NiftyFixedProfile = new(() => ReadNiftyProfile("NSE-R4"));
    private static readonly Lazy<string> NiftyFirstReturnProfile = new(() => ReadNiftyProfile("NSE-R5"));

    private static (string Policy, string Profile) ScalpReviewer(ScalpSession state) =>
        (state.Market, state.TargetRule, state.PullbackRule) switch
        {
            ("india", ScalpTargetRule.Fixed50, ScalpPullbackRule.FirstReturn10) => ("NSE-R5", NiftyFirstReturnProfile.Value),
            ("us", ScalpTargetRule.TwoR, ScalpPullbackRule.FirstReturn10) => ("QQQ-R2", QqqFirstReturnProfile),
            ("india", ScalpTargetRule.Fixed50, ScalpPullbackRule.LegacyTouch) => ("NSE-R4", NiftyFixedProfile.Value),
            ("india", ScalpTargetRule.TwoRWithFloor, ScalpPullbackRule.LegacyTouch) => ("NSE-R2", NiftyFloorProfile.Value),
            ("india", ScalpTargetRule.TwoR, ScalpPullbackRule.LegacyTouch) => ("NSE-R1", NiftyProfile.Value),
            ("us", ScalpTargetRule.TwoR, ScalpPullbackRule.LegacyTouch) => ("QQQ-R1", QqqProfile),
            _ => throw Conflict("Unsupported scalping review policy.")
        };

    private static string ReadNiftyProfile(string policy)
    {
        using var reader = new StreamReader(typeof(PortfolioService).Assembly.GetManifestResourceStream($"Scalping.{policy}")
            ?? throw Conflict("NIFTY review profile missing."));
        var text = reader.ReadToEnd();
        return text[text.IndexOf("You are a blinded", StringComparison.Ordinal)..].Trim();
    }

    private const string QqqProfile = """
        You are an approval filter for one simulated QQQ directional points trade, policy QQQ-R1.
        No tools, external information, real orders or guessing the date. Only the supplied eligible side.
        The first open is shifted to 25000. All timestamps are New York regular session time.
        History rows contain 5m OHLC, EMA9/21/40 and corresponding 1m OHLC from 09:30 ET.
        trailing_1m contains the remaining completed minutes. session_mean is the unweighted 5m HLC3 mean.
        Assess the aligned EMA pullback or confirmed chart break now. Consider pressure, acceptance,
        momentum, opening range, chart structure, noise and remaining scaled daily room. Tight stops
        and prior drawdown are context, not hard blocks. Do not change timing, price, side or exits.
        Entry is a subsequent complete minute's open. Protection is on touch within observed bars.
        2R requires a 5m close for EMA or 1m for breaks. Five entries max, flat 20 minutes before close.
        APPROVE credible continuation or REJECT a specific conflict. Give a concise reason in <=220 characters.
        """;

    private const string QqqFirstReturnProfile = """
        You are an approval filter for one simulated QQQ directional points trade, policy QQQ-R2.
        No tools, external information, real orders or guessing the date. Only the supplied eligible side.
        The first open is shifted to 25000. All timestamps are New York regular session time.
        History rows contain 5m OHLC, EMA9/21/40 and corresponding 1m OHLC from 09:30 ET.
        trailing_1m contains the remaining completed minutes. session_mean is the unweighted 5m HLC3 mean.
        The detector selected a first EMA return after pullback_displacement_points (EMA21 supersedes EMA9),
        a confirmed session-average bounce/rejection including a reclaim or failed reclaim, or a chart break.
        EMA touches are exact. Do not require a directional candle on ordinary EMA returns or a second signal.
        Assess pressure, acceptance, momentum, opening range, chart structure, noise and remaining daily room.
        Tight stops and prior drawdown are context, not hard blocks. Do not change timing, price, side or exits.
        Entry is a subsequent complete minute's open. Protection is on touch within observed bars.
        2R requires a 5m close for EMA or session average, 1m for breaks. Five entries max, flat 20 minutes before close.
        APPROVE credible continuation or REJECT a specific conflict. Give a concise reason in <=220 characters.
        """;

    private static readonly JsonElement ScalpFormat = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"json_schema","name":"entry_signoff","strict":true,"schema":{
          "type":"object","additionalProperties":false,
          "required":["policy","decision","side","confidence","market_condition","entry_quality","stop_quality","reason"],
          "properties":{
            "policy":{"type":"string","enum":["NSE-R1","NSE-R2","NSE-R4","NSE-R5","QQQ-R1","QQQ-R2"]},
            "decision":{"type":"string","enum":["APPROVE","REJECT"]},
            "side":{"type":"string","enum":["CALL","PUT"]},"confidence":{"type":"integer"},
            "market_condition":{"type":"string","enum":["TRENDING","RANGING","TRANSITION","UNCLEAR"]},
            "entry_quality":{"type":"string","enum":["STRONG","FAIR","WEAK"]},
            "stop_quality":{"type":"string","enum":["VALID","TIGHT","POOR"]},"reason":{"type":"string"}}}}
        """);

    internal static (bool Approved, string Detail) ParseSignoff(string answer, string policy, int direction)
    {
        using var doc = JsonDocument.Parse(answer);
        var root = doc.RootElement;
        string? Get(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 8 ||
            Get("policy") != policy ||
            Get("side") != (direction == 1 ? "CALL" : "PUT") || Get("decision") is not ("APPROVE" or "REJECT") ||
            Get("market_condition") is not ("TRENDING" or "RANGING" or "TRANSITION" or "UNCLEAR") ||
            Get("entry_quality") is not ("STRONG" or "FAIR" or "WEAK") ||
            Get("stop_quality") is not ("VALID" or "TIGHT" or "POOR") ||
            !root.TryGetProperty("confidence", out var confidence) || confidence.ValueKind != JsonValueKind.Number ||
            !confidence.TryGetInt32(out int score) || score is < 0 or > 100 ||
            Get("reason") is not { Length: > 0 and <= 220 } reason || string.IsNullOrWhiteSpace(reason))
            throw new JsonException("Invalid entry signoff.");
        return (Get("decision") == "APPROVE", $"{Get("decision")} ({score}): {reason}");
    }

    private async Task ReviewScalp(PortfolioActor owner, ScalpRun run, ScalpSession state, ScalpSignal signal,
        DateTimeOffset observed, IDataProtectionProvider keys, IHttpClientFactory clients, CancellationToken ct)
    {
        var at = state.Bars[^1].Start.AddMinutes(1);
        var (policy, profile) = ScalpReviewer(state);
        var digest = Digest(profile + "\n" + signal.Snapshot);
        var reviews = db.Set<ScalpReview>();
        var saved = await reviews.AsNoTracking().Where(r => r.PortfolioId == run.PortfolioId &&
            r.SignalAt == at && (r.RunId == run.Id || run.Simulation && r.ModelId == run.ModelId &&
                r.ModelVersion == run.ModelVersion && r.Digest == digest && (r.Answer != null || r.Failure != null)))
            .OrderByDescending(r => r.RunId == run.Id)
            .ThenByDescending(r => db.Set<ScalpRun>().Any(s => s.Id == r.RunId && !s.Simulation))
            .ThenBy(r => r.RunId).FirstOrDefaultAsync(ct);
        if (saved != null)
        {
            if (saved.Digest != digest || saved.ModelId != run.ModelId || saved.ModelVersion != run.ModelVersion ||
                saved.Reserved > run.DailyBudget - state.DailySpent)
                throw Conflict("Review receipt changed or exceeds remaining daily budget.");
            state.DailySpent += saved.Charged;
            var result = saved.Answer == null ? (false, saved.Failure ?? "Interrupted attempt; no paid retry.")
                : ParseSignoff(saved.Answer, policy, signal.Direction);
            state.Respond(signal, at, observed.AddMilliseconds(saved.ElapsedMs), result.Item1, result.Item2,
                reused: true, failure: saved.Answer == null ? "failed" : null);
            return;
        }
        if (run.Simulation && run.Budget == 0)
            throw Conflict("No matching recorded review. Confirm a separate simulation budget to run the model.");
        var model = await ScalpModel(owner.TenantId, run.ModelId, run.ModelVersion, ct);
        using var http = clients.CreateClient("portfolio-foundry");
        var reviewer = new FoundryReview(model, PortfolioProtection.Model(keys, model).Unprotect(model.ProtectedKey),
            run.DailyBudget, http);
        var call = reviewer.Bound(profile, signal.Snapshot, ScalpFormat, 2048, state.DailySpent);
        if (call == null || !run.Simulation && call.MaxMicroUsd > run.Budget - run.Spent)
        {
            state.Respond(signal, at, observed, false, "Daily review cap or model context exhausted.", null, "blocked");
            return;
        }
        if (call.MaxMicroUsd > run.Budget - run.Spent) throw Conflict("Simulation review cap exhausted. No further calls.");
        var reservation = new ScalpReview
        {
            PortfolioId = run.PortfolioId, RunId = run.Id, SignalAt = at, Digest = digest,
            ModelId = model.Id, ModelVersion = model.Version, Reserved = (int)call.MaxMicroUsd, Charged = (int)call.MaxMicroUsd
        };
        var began = clock.GetUtcNow();
        var remaining = at.AddSeconds(30) - (run.Simulation ? observed : began);
        if (remaining <= TimeSpan.Zero)
        {
            state.Respond(signal, at, observed, false, "Review deadline elapsed.", null, "expired");
            return;
        }
        await MutateAsync(owner, run.PortfolioId, null, async (book, now) =>
        {
            await CheckLease(run, book, now, true, ct);
            run.Spent += reservation.Reserved;
            reviews.Add(reservation);
            return true;
        }, ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(remaining);
        bool approved = false;
        string detail;
        try
        {
            var response = await reviewer.ReviewCandidateAsync(call, deadline.Token);
            var u = response.Usage;
            if (u.InputTokens <= 0 || u.InputTokens > call.InputBound || u.OutputTokens <= 0 ||
                u.OutputTokens > call.OutputCap || u.CachedInputTokens < 0 || u.CachedInputTokens > u.InputTokens ||
                response.OutputText.Length > 2048) throw new JsonException("Review outside reserved limits.");
            reservation.InputTokens = u.InputTokens;
            reservation.OutputTokens = u.OutputTokens;
            reservation.Charged = (int)decimal.Ceiling(u.InputTokens * model.InputRate + u.OutputTokens * model.OutputRate);
            (approved, detail) = ParseSignoff(response.OutputText, policy, signal.Direction);
            reservation.Answer = response.OutputText;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is PortfolioError or HttpRequestException or OperationCanceledException or TimeoutException or JsonException)
        {
            // Never persist provider response bodies, exception text, request URIs or headers.
            var reason = ex switch
            {
                HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status} {status}",
                HttpRequestException httpError => $"HTTP transport: {httpError.HttpRequestError}",
                OperationCanceledException or TimeoutException => "request timed out",
                JsonException => "invalid signoff or usage",
                PortfolioError => "invalid or incomplete model response",
                _ => throw new InvalidOperationException("Unexpected review error.")
            };
            detail = $"Review failed ({reason}); no paid retry.";
            if (reservation.InputTokens == 0)
                detail += FormattableString.Invariant($" USD {reservation.Reserved / 1_000_000m:0.000000} reserved; billing unconfirmed.");
            reservation.Failure = detail;
        }
        var ended = clock.GetUtcNow();
        var answered = run.Simulation ? observed + (ended - began) : ended;
        reservation.ElapsedMs = (int)Math.Ceiling((answered - observed).TotalMilliseconds);
        run.Spent -= reservation.Reserved - reservation.Charged;
        state.DailySpent += reservation.Charged;
        state.Respond(signal, at, observed.AddMilliseconds(reservation.ElapsedMs), approved, detail,
            failure: reservation.Failure == null ? null : "failed");
    }
}
