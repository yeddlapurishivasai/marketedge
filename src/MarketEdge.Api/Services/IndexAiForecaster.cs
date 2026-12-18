using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.Extensions.Options;

namespace MarketEdge.Api.Services;

internal sealed record AiForecast(RangeOutlook[] Outlooks, string[] Reasons,
    string Model, AiInferenceUsage Usage, decimal? Cost);

public sealed class IndexAiForecaster(IAzureAiFoundryClient foundry, IOptions<AzureAiFoundryOptions> deployment,
    IAiAnalysisCostCalculator costs)
{
    internal const string Version = "independent-ranges.v2";
    private const int MaxInput = OptionsAiValidation.MaxInputTokens, MaxOutput = OptionsAiValidation.MaxOutputTokens;
    internal const string Instructions = """
        Forecast index movement independently from the supplied market evidence. Return JSON only, one item per role in order.
        All four endpoints are signed percentage changes from the same captured index anchor (0%); not prices or fractions.
        Give a plausible remaining path low/high through each target including 0%, and a distinct terminal close band within it.
        Both lows must be strictly below their highs. Expiry travel must encompass day travel. Include overnight gaps.
        Model adverse travel separately from terminal bias. Test gap failure and reversal before extrapolating an early move.
        Opening evidence is provisional before four completed 5m bars. Expiry-day gamma can amplify premium moves.
        Straddle breakevens are not path bounds. Target the official close, not the last intraday tick.
        Choose direction versus the anchor: Bullish if the close midpoint is higher, Bearish if lower, Neutral for a
        balanced outlook with a close band spanning 0%. Use the target's fundamentalPct for directional evidence only.
        day-expiry is one combined forecast. Choose one available factor per target and one risk. No orders or trading verdicts.
        closeReturnsPct are latest completed 1,5,20-session returns. Chart and OI offsets are percentages from the anchor.
        VIX and crude=[value,change%,range%,ageMinutes,dated]. RV and IV are annual percentages.
        IV,skew and differences in points of volatility. Greeks=[delta,gamma,theta/day,vega/vol-point,rho/rate-point].
        VIX is NIFTY volatility, not direction. OI peaks are not guaranteed barriers. Missing=null, never zero.
        """;

    private static readonly Dictionary<string, string> Factors = new()
    {
        ["horizon"] = "Remaining trading time and gap exposure.",
        ["trend"] = "Recent index momentum.",
        ["earnings"] = "Reported earnings growth and breadth.",
        ["volatility"] = "Observed or option-implied volatility.",
        ["skew"] = "Relative put and call volatility.",
        ["levels"] = "Chart support and resistance."
    };
    private static readonly Dictionary<string, string> Risks = new()
    {
        ["gaps"] = "A gap can move the index outside the travel range and bypass an exit level.",
        ["volatility"] = "A volatility expansion can invalidate both estimated bands.",
        ["liquidity"] = "Spread widening or lost liquidity may invalidate the reference prices.",
        ["coverage"] = "Limited comparable observations reduce the strength of the estimate."
    };

    internal static readonly JsonElement ResponseFormat = JsonSerializer.SerializeToElement(new
    {
        type = "json_schema", name = "index_range_forecast", strict = true,
        schema = new
        {
            type = "object", additionalProperties = false, required = new[] { "targets", "risk" },
            properties = new
            {
                targets = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object", additionalProperties = false,
                        required = new[] { "role", "travelLowPct", "travelHighPct", "closeLowPct", "closeHighPct", "direction", "factor" },
                        properties = new
                        {
                            role = new { type = "string", @enum = new[] { "day", "expiry", "day-expiry" } },
                            travelLowPct = new { type = "number" }, travelHighPct = new { type = "number" },
                            closeLowPct = new { type = "number" }, closeHighPct = new { type = "number" },
                            direction = new { type = "string", @enum = new[] { "Bullish", "Neutral", "Bearish" } },
                            factor = new { type = "string", @enum = Factors.Keys }
                        }
                    }
                },
                risk = new { type = "string", @enum = Risks.Keys }
            }
        }
    });
    private static readonly int FormatTokens = OptionsAiValidation.CountInputTokens("", ResponseFormat.GetRawText());

    private static object? Greeks(OptionGreeks? g) => g == null ? null :
        new[] { Math.Round(g.Delta, 4), Math.Round(g.Gamma, 7), Math.Round(g.Theta, 3),
            Math.Round(g.Vega, 3), Math.Round(g.Rho, 3) };
    private static string[] AvailableFactors(AnalysisMarket market, RangeEvidence facts, AnalysisSlot slot, string role)
    {
        var factors = new List<string> { "horizon" };
        if (market.Statistics.IntradayChangePct.HasValue || market.Statistics.Return1Pct.HasValue) factors.Add("trend");
        if (role != "day" && facts.Financials is { } summary && summary.Total > summary.GrowthUnknown)
            factors.Add("earnings");
        var date = role == "day" ? DateOnly.FromDateTime(market.DayTarget!.Value.Date) : slot.Expiry;
        var metric = market.Derivatives.FirstOrDefault(x => x.Expiry == date);
        if (metric?.AtmIvPct != null || market.Statistics.RealisedVolPct.HasValue) factors.Add("volatility");
        if (metric?.SkewIvPoints != null) factors.Add("skew");
        if (market.Levels.Charts.Any(c => c.Support != null || c.Resistance != null)) factors.Add("levels");
        return factors.ToArray();
    }

    private static string BuildInput(string index, AnalysisSlot slot, AnalysisMarket market, RangeEvidence evidence,
        AnalysisCalendar.Target[] targets)
    {
        var spot = market.Levels.Spot;
        var s = market.Statistics;
        decimal? Round(decimal? value) => value.HasValue ? decimal.Round(value.Value, 4) : null;
        decimal? Distance(decimal? price) => Round((price / spot - 1) * 100);
        decimal? Relative(decimal? amount) => Round(amount / spot * 100);
        var f = evidence.Financials;
        object? Quote(MarketInputQuote? q) => q == null ? null :
            new object?[] { Round(q.LastPrice), Round(q.ChangePct), Round((q.High - q.Low) / q.PreviousClose * 100),
                (long)(market.Cutoff - q.ObservedAt).TotalMinutes, q.Delayed };
        var focus = market.Derivatives.FirstOrDefault(x => x.Expiry == slot.Expiry);
        var oi = market.Levels.Expiries.FirstOrDefault(x => x.Expiry == slot.Expiry);
        string Serialize(bool compact) => JsonSerializer.Serialize(new
        {
            index, slot = slot.Id, asOf = market.Cutoff, basis = market.Levels.Basis,
            anchorAt = market.Levels.SpotObservedAt,
            closeReturnsPct = new[] { Round(s.Return1Pct), Round(s.Return5Pct), Round(s.Return20Pct) },
            quarter = evidence.Quarter, membersAsOf = evidence.MembershipDate,
            growth = f == null ? null : new { sales = Round(f.Sales.Value), op = Round(f.OperatingProfit.Value),
                pat = Round(f.Pat.Value), epsMedian = Round(f.Eps.Value), growing = Round(f.GrowingPct),
                reported = Round(f.ReportedPct), patLossBases = f.Pat.NegativeBases },
            pe = new object?[] { evidence.PeDate, Round(evidence.Pe), Round(evidence.PeChangePct), Round(evidence.PriceChangePct) },
            trend = new { atrPct = Relative(s.Atr14), rvPct = Round(s.RealisedVolPct), gap = Round(s.GapPct),
                completed5m = s.CompletedBars, openingBreak = s.OpeningBreak, gapFilled = s.GapFilled,
                last15Pct = Round(s.RecentMovePct), reversal = s.Reversal,
                intraday = Round(s.IntradayChangePct), openLowPct = Distance(s.OpeningLow), openHighPct = Distance(s.OpeningHigh) },
            chartOffsets = market.Levels.Charts.Select(c => new object?[] { c.Timeframe, Distance(c.Support), Distance(c.Resistance) }),
            oiOffsets = oi == null ? null : new { support = Distance(oi.Support), resistance = Distance(oi.Resistance),
                peakPut = Distance(oi.HighestPutOi?.Strike), peakCall = Distance(oi.HighestCallOi?.Strike),
                peakPutCallRatio = oi.HighestCallOi?.OpenInterest > 0
                    ? Round((decimal?)oi.HighestPutOi?.OpenInterest / oi.HighestCallOi.OpenInterest) : null },
            vix = Quote(market.Levels.IndiaVix), mcx = Quote(market.Levels.CrudeOil),
            atm = focus == null ? null : new { cePct = Relative(focus.Call?.Premium), pePct = Relative(focus.Put?.Premium),
                straddlePct = Relative(focus.Straddle), differencePct = Relative(focus.PremiumDifference),
                iv = Round(focus.AtmIvPct), skew = Round(focus.SkewIvPoints), wingsPct = Relative(focus.WingPriceDifference),
                movePct = Round(focus.ImpliedMovePct), basisPct = Relative(focus.BasisPoints),
                callGreeks = Greeks(focus.Call?.Greeks), putGreeks = Greeks(focus.Put?.Greeks) },
            termIv = compact ? null : market.Derivatives.Select(m => new object?[] { m.Expiry, Round(m.AtmIvPct) }),
            targets = targets.Select(t => new
            {
                role = t.Role, at = t.At, sessions = t.Count,
                fundamentalPct = t.Role == "day" ? 0 : evidence.EffectiveWeight(slot),
                factors = AvailableFactors(market, evidence, slot, t.Role)
            })
        });
        var input = Serialize(false);
        if (OptionsAiValidation.CountInputTokens(Instructions, input) + FormatTokens > MaxInput - 128) input = Serialize(true);
        if (OptionsAiValidation.CountInputTokens(Instructions, input) + FormatTokens > MaxInput - 128)
            throw new InvalidOperationException("Analysis exceeds the input budget.");
        return input;
    }

    internal async Task<AiForecast> ForecastAsync(string index, AnalysisSlot slot, AnalysisMarket market,
        RangeEvidence facts, CancellationToken ct)
    {
        var expected = AnalysisCalendar.Targets(market, slot);
        if (expected.Length == 0 || expected[^1].At != slot.TargetAt || market.Levels.Spot <= 0)
            throw new InvalidOperationException("Missing forecast anchor or verified target.");
        var input = BuildInput(index, slot, market, facts, expected);
        var response = await foundry.CreateTransientResponseAsync(Instructions, input, MaxOutput, ResponseFormat, ct);
        var usage = response.Usage;
        if (usage.InputTokens is <= 0 or > MaxInput || usage.OutputTokens is <= 0 or > MaxOutput
            || usage.CachedInputTokens < 0 || usage.CachedInputTokens > usage.InputTokens
            || response.OutputText.Length > MaxOutput * 8
            || OptionsAiValidation.CountInputTokens("", response.OutputText) > MaxOutput)
            throw new InvalidOperationException("Foundry response outside budget.");
        using var json = JsonDocument.Parse(response.OutputText);
        var root = json.RootElement;
        static void Require(bool valid)
        {
            if (!valid) throw new JsonException("Invalid independent range forecast.");
        }
        static void Fields(JsonElement node, params string[] fields) =>
            Require(node.ValueKind == JsonValueKind.Object && node.EnumerateObject().Select(x => x.Name)
                .Order().SequenceEqual(fields.Order()));
        Fields(root, "targets", "risk");
        var targets = root.GetProperty("targets");
        Require(targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() == expected.Length);
        var outlooks = new List<RangeOutlook>();
        var reasons = new List<string>();
        var spot = market.Levels.Spot;
        for (var i = 0; i < expected.Length; i++)
        {
            var date = expected[i];
            var target = targets[i];
            Fields(target, "role", "travelLowPct", "travelHighPct", "closeLowPct", "closeHighPct", "direction", "factor");
            Require(target.GetProperty("role").GetString() == date.Role);
            decimal Level(string key)
            {
                var pct = target.GetProperty(key).GetDecimal();
                Require(pct is > -100 and < 100);
                return decimal.Round(spot * (1 + pct / 100m), 2);
            }
            var travel = new PriceBand(Level("travelLowPct"), Level("travelHighPct"));
            var close = new PriceBand(Level("closeLowPct"), Level("closeHighPct"));
            Require(travel != close && travel.Low > 0 && travel.Low <= spot && travel.High >= spot &&
                travel.Low <= close.Low && close.Low < close.High && close.High <= travel.High);
            if (i > 0)
                Require(travel.Low <= outlooks[0].Travel.Low && travel.High >= outlooks[0].Travel.High);
            var direction = target.GetProperty("direction").GetString() ?? "";
            var midpoint = (close.Low + close.High) / 2;
            Require(direction switch
            {
                "Bullish" => midpoint > spot,
                "Bearish" => midpoint < spot,
                "Neutral" => close.Low <= spot && close.High >= spot,
                _ => false
            });
            var factor = target.GetProperty("factor").GetString() ?? "";
            Require(AvailableFactors(market, facts, slot, date.Role).Contains(factor));
            outlooks.Add(new(date.Role, date.Label, date.At, travel, close, direction, null));
            reasons.Add($"{date.Label}: {Factors[factor]}");
        }
        var risk = root.GetProperty("risk").GetString() ?? "";
        Require(Risks.ContainsKey(risk));
        reasons.Add(Risks[risk]);
        var options = deployment.Value;
        decimal? cost = options.InputUsdPerMillionTokens > 0 && options.OutputUsdPerMillionTokens > 0
            ? costs.CalculateWithoutTools([usage]).TotalCostUsd : null;
        return new(outlooks.ToArray(), reasons.ToArray(), options.Model, usage, cost);
    }
}
