using System.Data.Common;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed class IndexAnalysisService(MarketEdgeDbContext db, OptionChainService chain, OptionsSettings settings,
    IndexFundamentalsService fundamentals, IndexTechnicalsService technicals, IndexAiForecaster forecaster,
    IndexAnalysisHistory history, TimeProvider clock)
{
    private static AnalysisResponse Disconnected() =>
        new(null, null, null, "Zerodha login changed or expired. Reconnect and refresh.", Disconnected: true);

    public async Task<AnalysisResponse> RunAsync(string user, AnalysisRequest request, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(165));
        var (claim, replay) = await history.ClaimAsync(user, request, budget.Token);
        if (claim == null) return new(null, replay, null, null, true);
        try
        {
            var input = await chain.CaptureAsync(user, request.IndexCode, request.Slot, budget.Token);
            if (input == null) return Disconnected();
            var response = await PredictAsync(user, input, request, budget.Token);
            if (response.Prediction is { Source: "ai" } prediction)
                await history.CompleteAsync(claim, prediction, budget.Token);
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Analysis deadline exceeded. Check history before retrying.");
        }
        finally
        {
            if (claim.Status == "running") await history.FailAsync(claim);
        }
    }

    private async Task<AnalysisResponse> PredictAsync(string user, AnalysisInputs input, AnalysisRequest request, CancellationToken ct)
    {
        var slot = input.Slots.Single(x => x.Id == request.Slot);
        var pricing = await IndexPricingInputs.ResolveAsync(db, settings, input.IndexCode, input.Cutoff, ct);
        if (request.ExpectedExpiry.HasValue && slot.Expiry.HasValue && request.ExpectedExpiry != slot.Expiry)
            return new(OptionChainService.Prepare(input, pricing).Market, null, null,
                "The listing rolled to a new expiry. Review the refreshed date and run again.");
        var notes = new List<string>();
        IndexFundamentalsResult? financials = null;
        IndexTechnicalsResult? valuation = null;
        try { financials = await fundamentals.GetAsync(input.IndexCode, null, ct, input.Cutoff); }
        catch (Exception e) when (e is DbException or InvalidOperationException)
        {
            notes.Add("Quarterly financials unavailable or inconsistent.");
        }
        try { valuation = await technicals.GetAsync(input.IndexCode, "all", ct, input.Cutoff); }
        catch (DbException) { notes.Add("Valuation history unavailable."); }
        input = IndexRangeEngine.MatchCloses(input, valuation, notes);
        var (market, prices) = OptionChainService.Prepare(input, pricing);
        var today = DateOnly.FromDateTime(input.Cutoff.Date);
        var facts = IndexRangeEngine.Evidence(financials, valuation, today);
        if (facts.Pe == null) notes.Add("Recent paired P/E and close unavailable.");
        if (facts.Financials is { Total: > 0 } f)
            notes.Add($"Quarter {facts.Quarter:yyyy-MM-dd}: {f.Reported}/{f.Total} reported; membership {facts.MembershipDate:yyyy-MM-dd}.");
        else notes.Add("No recent verified quarter and membership pair. Company growth excluded.");
        if (facts.PeDate.HasValue && facts.Pe.HasValue) notes.Add($"Valuation context through {facts.PeDate:yyyy-MM-dd}.");
        if (input.Levels.IndiaVix == null || input.Levels.CrudeOil == null)
            notes.Add("VIX or crude context incomplete.");
        if (input.Levels.Basis != "live") notes.Add("Last-session planning only. Revalidate with a fresh live run.");
        if (input.Levels.FromDailyClose) notes.Add("The price anchor is the completed Zerodha daily close, not a live quote.");
        if (slot.UnavailableReason != null) notes.Add(slot.UnavailableReason);
        var plan = IndexRangeEngine.Build(input, slot, facts, market);
        notes.AddRange(plan.Limitations);
        if (!await CurrentAsync(user, input, ct)) return Disconnected();
        if (plan.Groups.Length == 0) return new(market, null, null, string.Join(" ", notes));
        var calculated = plan.Groups.Select(g => g.Cases.Single(c => c.Id == "base").Outlook).ToArray();
        AiForecast? ai = null;
        string? error = null;
        if (!plan.Complete) error = "Partial calculation only: a required target or comparable history is unavailable.";
        else if (!settings.AiEnabled) error = "AI analysis is disabled.";
        else
        {
            using var inference = CancellationTokenSource.CreateLinkedTokenSource(ct);
            inference.CancelAfter(TimeSpan.FromSeconds(50));
            try { ai = await forecaster.ForecastAsync(input.IndexCode, slot, market, facts, inference.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "Foundry timed out."; }
            catch (HttpRequestException ex) { error = ProviderFailure(ex.StatusCode); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException
                or FormatException or OverflowException)
            {
                error = "Foundry unavailable, invalid forecast or token budget exceeded.";
            }
        }
        if (!await CurrentAsync(user, input, ct)) return Disconnected();
        var now = clock.GetUtcNow().ToOffset(KiteRead.Ist);
        if (input.CoverageIssue != null) notes.Add(input.CoverageIssue);
        if (ai != null)
        {
            foreach (var target in ai.Outlooks)
            {
                var group = plan.Groups.Single(g => g.Role == target.Role);
                var downside = input.Levels.Spot - target.Travel.Low;
                var move = market.Derivatives.FirstOrDefault(m => m.Expiry == DateOnly.FromDateTime(target.TargetAt.Date))?.ImpliedMove;
                if (downside < group.AdverseMove || downside < move)
                    notes.Add($"{target.Label}: AI downside is narrower than the historical adverse excursion or matching implied move. Not a loss limit.");
            }
        }
        var stops = TrendStops.Build(input, slot, calculated, now);
        var priced = prices.SingleOrDefault(x => x.Metrics.Expiry == slot.Expiry);
        for (var i = 0; i < stops.Length; i++)
            stops[i] = Screen(input, slot, pricing, priced, calculated[i], ai?.Outlooks[i], stops[i], now);
        var output = new PredictionOutput(input.IndexCode, slot.Id, slot.Expiry, input.Cutoff, now,
            slot.FundamentalPct, plan.EffectiveWeight, ai?.Outlooks ?? calculated,
            null, null, ai?.Reasons ?? [], notes.Distinct().ToArray(),
            ai == null ? "calculated" : "ai", ai?.Model ?? "", IndexRangeEngine.Version,
            IndexAiForecaster.Version, ai?.Usage.InputTokens ?? 0, ai?.Usage.OutputTokens ?? 0, ai?.Cost,
            ai == null ? null : calculated, Stops: stops, PricingSource: pricing.PricingSource, PricingAsOf: pricing.PricingAsOf);
        return new(market, output, null, error);
    }

    internal static TargetStops Screen(AnalysisInputs input, AnalysisSlot slot, OptionsSettings pricing,
        PricedExpiry? priced, RangeOutlook calculated, RangeOutlook? ai, TargetStops stops, DateTimeOffset now)
    {
        SpreadSide Select(string side, StopSide stop)
        {
            SpreadSide Block(string reason) => new(side, null, reason);
            if (stop.Status != "confirmed" || stop.Basis != "future" || stops.Symbol == null || stops.FutureExpiry == null)
                return Block(stop.Reason ?? "Confirmed futures stop required.");
            if (ai == null) return Block("Both forecasts required.");
            if (stops.ValidUntil == null || now >= stops.ValidUntil) return Block("Snapshot expired.");
            if (now >= input.DayTarget?.AddMinutes(-30)) return Block("Entry window closed.");
            if (pricing.RiskFreeRate == null || pricing.DividendYield == null) return Block("Verified rate and yield required.");
            if (priced == null || priced.Metrics.Forward == null) return Block("Missing same-expiry forward.");
            if (!pricing.EnableSpreadReferences) return Block("Spread screening pending validation.");
            var exit = new FuturesExit(stops.Symbol, stops.FutureExpiry.Value, stops.Put.Level, stops.Call.Level,
                stops.CandleMinutes, stops.ExitBy);
            var result = CreditSpreads.Select(input, slot, priced, pricing, side, calculated, ai, exit);
            return result.Pair == null && input.CoverageIssue != null
                ? result with { Reason = $"{result.Reason} {input.CoverageIssue}" } : result;
        }
        return stops with
        {
            Put = stops.Put with { Spread = Select("PE", stops.Put) },
            Call = stops.Call with { Spread = Select("CE", stops.Call) }
        };
    }

    internal static string ProviderFailure(System.Net.HttpStatusCode? status) => (int?)status switch
    {
        400 or 422 => $"Foundry rejected the request (HTTP {(int)status.Value}). Check the deployment's Responses API and structured output support.",
        401 or 403 => $"Foundry denied access (HTTP {(int)status.Value}). Check the API's Foundry credentials and permissions.",
        404 => "Foundry endpoint or model deployment not found (HTTP 404).",
        429 => "Foundry rate limit or quota reached (HTTP 429). Retry later.",
        >= 500 => $"Foundry service unavailable (HTTP {(int)status.Value}). Retry later.",
        null => "Could not reach Foundry. Check service connectivity.",
        _ => $"Foundry request failed (HTTP {(int)status.Value})."
    };

    private async Task<bool> CurrentAsync(string user, AnalysisInputs input, CancellationToken ct)
    {
        var expires = await db.OptionsConnections.AsNoTracking().Where(x => x.UserKey == user && x.Id == input.ConnectionId
            && x.BrokerUserId == input.BrokerId && x.LoginAt == input.LoginAt && x.UpdatedAt == input.ConnectionUpdatedAt
            && x.Status == "connected").Select(x => x.ExpiresAt).SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow().ToOffset(KiteRead.Ist);
        AnalysisCalendar.CheckBoundary(input.Cutoff, now, input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(input.Cutoff.Date)));
        return expires > now.UtcDateTime;
    }
}
