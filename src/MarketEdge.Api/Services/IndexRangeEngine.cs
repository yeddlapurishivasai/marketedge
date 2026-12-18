using MarketEdge.Api.Models;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.Services;

internal sealed record RangeEvidence(IndexFundamentalsSummary? Financials, DateOnly? Quarter, DateOnly? MembershipDate,
    decimal? Pe, DateOnly? PeDate, decimal? PeChangePct, decimal? PriceChangePct, decimal FundamentalSignal, decimal Coverage)
{
    internal decimal EffectiveWeight(AnalysisSlot slot) => decimal.Round(slot.FundamentalPct * Coverage, 2);
}
internal sealed record RangeCase(string Id, RangeOutlook Outlook);
internal sealed record RangeGroup(string Role, RangeCase[] Cases, decimal AdverseMove = 0);
internal sealed record RangePlan(RangeGroup[] Groups, decimal EffectiveWeight, string[] Limitations, bool Complete);

internal static class IndexRangeEngine
{
    internal const string Version = "index-ranges.v3";
    private const int MinimumSamples = 8;
    private sealed record Window(decimal Low, decimal High, decimal End);

    private static decimal Clamp(decimal x) => Math.Clamp(x, -1m, 1m);
    private static decimal Pct(decimal current, decimal prior) => 100 * (current / prior - 1);

    internal static RangeEvidence Evidence(IndexFundamentalsResult? fundamentals, IndexTechnicalsResult? valuation,
        DateOnly today)
    {
        var points = valuation?.Points.TakeLast(21).ToArray() ?? [];
        var latest = points.LastOrDefault();
        var usablePe = latest is { Pe: > 0, Close: > 0 } && latest.Date >= today.AddDays(-7);
        var peMove = usablePe && points.Length == 21 && points[0] is { Pe: > 0, Close: > 0 }
            ? Pct(latest!.Pe!.Value, points[0].Pe!.Value) : (decimal?)null;
        var priceMove = peMove.HasValue ? Pct(latest!.Close!.Value, points[0].Close!.Value) : (decimal?)null;
        var summary = fundamentals is { MembershipStatus: "available" } && fundamentals.QuarterEnd >= today.AddDays(-185)
            ? fundamentals.Summary : null;
        decimal signal = 0, coverage = 0;
        if (summary is { Total: > 0 })
        {
            // Each growth vote saturates at +/-25%; incomplete comparisons reduce its influence.
            foreach (var metric in new[] { summary.Sales, summary.OperatingProfit, summary.Pat, summary.Eps })
            {
                if (metric.Value is not decimal growth) continue;
                var weight = (decimal)metric.Comparable / summary.Total;
                signal += weight * Clamp(growth / 25);
                coverage += weight;
            }
            var compared = summary.Total - summary.GrowthUnknown;
            if (compared > 0)
            {
                signal += (2m * summary.Growing - compared) / summary.Total;
                coverage += (decimal)compared / summary.Total;
            }
        }
        if (priceMove.HasValue && peMove.HasValue)
        {
            signal += Clamp((priceMove.Value - peMove.Value) / 10);
            coverage++;
        }
        return new(summary, fundamentals?.QuarterEnd, fundamentals?.MembershipAsOf, usablePe ? latest?.Pe : null,
            latest?.Date, peMove, priceMove, coverage > 0 ? signal / coverage : 0, coverage / 6);
    }

    internal static AnalysisInputs MatchCloses(AnalysisInputs input, IndexTechnicalsResult? valuation, List<string> notes)
    {
        var observed = valuation?.IndexCode == input.IndexCode
            ? valuation.Points.Where(p => p.CapturedAt <= input.Cutoff.UtcDateTime && p.Close > 0)
                .ToDictionary(p => p.Date, p => p.Close!.Value) : [];
        var matched = 0;
        var daily = input.Daily.Select(b =>
        {
            if (!observed.TryGetValue(DateOnly.FromDateTime(b.At.Date), out var close)) return b;
            matched++;
            return b with { Close = close };
        }).ToArray();
        if (matched < daily.Length)
            notes.Add($"Official closes matched {matched}/{daily.Length} sessions; other dates use same-session daily close proxies.");
        return input with { Daily = daily };
    }

    internal static MarketStatistics Statistics(AnalysisInputs input)
    {
        var daily = input.Daily.TakeLast(21).ToArray();
        var ranges = daily.Zip(daily.Skip(1), (a, b) =>
            Math.Max(b.High, a.Close) - Math.Min(b.Low, a.Close)).ToArray();
        decimal? atr = ranges.Length >= 14 ? ranges.TakeLast(14).Average() : null;
        var returns = daily.Zip(daily.Skip(1), (a, b) => Math.Log((double)(b.Close / a.Close))).ToArray();
        decimal? vol = null;
        if (returns.Length == 20)
        {
            var mean = returns.Average();
            vol = (decimal)(100 * Math.Sqrt(252 * returns.Sum(x => (x - mean) * (x - mean)) / 19));
        }
        var date = input.Levels.SpotObservedAt.ToOffset(KiteRead.Ist).Date;
        var session = input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(date));
        var bars = input.Intraday.Where(b => b.At.Date == date && b.At.AddMinutes(5) <= input.Cutoff).ToArray();
        var prior = daily.LastOrDefault(x => x.At.Date < date);
        var opening = bars.Take(3).ToArray();
        var hasOpen = opening.Length > 0 && session?.OpenTime == TimeOnly.FromDateTime(opening[0].At.DateTime);
        var open = hasOpen ? opening[0].Open : null;
        var complete = hasOpen && opening.Length == 3 && opening[2].At - opening[0].At == TimeSpan.FromMinutes(10);
        var latest = bars.LastOrDefault();
        var recent = latest != null && bars.Length >= 4 && latest.At - bars[^4].At == TimeSpan.FromMinutes(15)
            ? Pct(latest.Close, bars[^4].Close) : (decimal?)null;
        var gapFilled = open > 0 && prior != null && open != prior.Close
            ? open > prior.Close ? bars.Any(b => b.Low <= prior.Close) : bars.Any(b => b.High >= prior.Close)
            : (bool?)null;
        var breakout = !complete || bars.Length < 4 ? null :
            latest!.Close < opening.Min(b => b.Low) ? "below" : latest.Close > opening.Max(b => b.High) ? "above" : "inside";
        var reversal = recent.HasValue && open > 0 && prior != null && open != prior.Close
            ? (open > prior.Close ? recent < 0 && breakout == "below" : recent > 0 && breakout == "above") : (bool?)null;
        decimal? Return(int sessions) => daily.Length > sessions ? Pct(daily[^1].Close, daily[^(sessions + 1)].Close) : null;
        return new(atr, vol, open > 0 && prior != null ? Pct(open.Value, prior.Close) : null,
            complete ? opening.Min(x => x.Low) : null, complete ? opening.Max(x => x.High) : null,
            open > 0 ? Pct(input.Levels.Spot, open.Value) : null, Return(1), Return(5), Return(20),
            bars.Length, breakout, gapFilled, recent, reversal);
    }

    private static decimal Quantile(IEnumerable<decimal> values, decimal q)
    {
        var ordered = values.Order().ToArray();
        var position = (ordered.Length - 1) * q;
        var lower = (int)position;
        return ordered[lower] + (ordered[(int)Math.Ceiling(position)] - ordered[lower]) * (position - lower);
    }

    private static List<Window> Paths(AnalysisInputs input, int count, Dictionary<DateOnly, Window>? tails)
    {
        var result = new List<Window>();
        if (count == 1 && tails != null) return tails.Values.ToList();
        var daily = input.Daily;
        var sessions = input.Sessions;
        if (tails != null) count--;
        if (count < 1 || count >= daily.Count) return result;
        var gaps = new int[daily.Count];
        for (var i = 1; i < daily.Count; i++)
        {
            gaps[i] = gaps[i - 1];
            var before = DateOnly.FromDateTime(daily[i - 1].At.Date);
            var after = DateOnly.FromDateTime(daily[i].At.Date);
            if (after <= before || after.DayNumber - before.DayNumber > 7) { gaps[i]++; continue; }
            for (var d = before.AddDays(1); d < after; d = d.AddDays(1))
                if (sessions.GetValueOrDefault(d)?.IsTradingDay == true) { gaps[i]++; break; }
        }
        for (var end = count; end < daily.Count; end++)
        {
            var start = end - count;
            if (gaps[end] != gaps[start]) continue;
            var anchor = daily[start].Close;
            var low = anchor;
            var high = anchor;
            for (var j = start + 1; j <= end; j++)
            {
                low = Math.Min(low, Math.Min(daily[j].Low, daily[j].Close));
                high = Math.Max(high, Math.Max(daily[j].High, daily[j].Close));
            }
            var window = new Window(low / anchor - 1, high / anchor - 1, daily[end].Close / anchor - 1);
            if (tails != null)
            {
                // Only join a remainder to its own subsequent sessions, never an unrelated path.
                if (!tails.TryGetValue(DateOnly.FromDateTime(daily[start].At.Date), out var tail)) continue;
                decimal Adjust(decimal r) => (1 + tail.End) * (1 + r) - 1;
                window = new(Math.Min(tail.Low, Adjust(window.Low)), Math.Max(tail.High, Adjust(window.High)), Adjust(window.End));
            }
            result.Add(window);
        }
        return result;
    }

    private static Dictionary<DateOnly, Window> RemainingSession(AnalysisInputs input, List<string> limits)
    {
        var samples = new Dictionary<DateOnly, Window>();
        if (input.DayTarget is not { } target) return samples;
        var minutes = (int)Math.Ceiling((target - input.Cutoff).TotalMinutes / 5) * 5;
        if (minutes <= 0) return samples;
        var closes = input.Daily.ToDictionary(b => DateOnly.FromDateTime(b.At.Date), b => b.Close);
        var unmatched = 0;
        foreach (var group in input.Intraday.Where(b => b.At.Date < target.Date).GroupBy(b => b.At.Date))
        {
            var day = DateOnly.FromDateTime(group.Key);
            var session = input.Sessions.GetValueOrDefault(day);
            var last = group.Last();
            var close = session?.CloseTime ?? TimeOnly.FromDateTime(target.DateTime);
            var end = new DateTimeOffset(day.ToDateTime(close), KiteRead.Ist);
            if (last.At.AddMinutes(5) != end || session?.IsTradingDay == false) continue;
            var portion = group.Where(b => b.At >= end.AddMinutes(-minutes)).ToArray();
            if (portion.Length != minutes / 5 || portion[0].At != end.AddMinutes(-minutes)
                || portion[0].Open is not decimal anchor || anchor <= 0) continue;
            if (!closes.TryGetValue(day, out var sessionClose)) { unmatched++; continue; }
            var terminal = sessionClose / anchor - 1;
            samples.Add(day, new(Math.Min(Math.Min(0, terminal), portion.Min(b => b.Low) / anchor - 1),
                Math.Max(Math.Max(0, terminal), portion.Max(b => b.High) / anchor - 1), terminal));
        }
        if (unmatched > 0) limits.Add($"{unmatched} intraday windows excluded without a matching daily close.");
        return samples;
    }

    private static decimal Technical(AnalysisInputs input, MarketStatistics stats, bool day)
    {
        var closes = input.Daily.TakeLast(day ? 5 : 20).Select(x => x.Close).ToArray();
        var spot = input.Levels.Spot;
        var scale = stats.Atr14 is > 0 ? stats.Atr14.Value : spot * 0.01m;
        var trend = closes.Length > 0 ? Clamp((spot - closes.Average()) / (2 * scale)) : 0;
        var intraday = stats.IntradayChangePct is decimal change ? Clamp(change * spot / (100 * scale)) : trend;
        return day ? 0.6m * intraday + 0.4m * trend : 0.2m * intraday + 0.8m * trend;
    }

    internal static RangePlan Build(AnalysisInputs input, AnalysisSlot slot, RangeEvidence fundamentals,
        AnalysisMarket market)
    {
        var limits = new List<string> { "Research estimates from overlapping windows, not calibrated probabilities." };
        var groups = new List<RangeGroup>();
        var weight = fundamentals.EffectiveWeight(slot);
        if (weight < slot.FundamentalPct) limits.Add("Incomplete or stale fundamentals reduced the directional weight.");
        if (slot.Overlap != null) limits.Add($"Same expiry as {slot.Overlap}; different horizon weights, not independent evidence.");
        if (input.DayTarget is not DateTimeOffset day || day <= input.Cutoff)
            return new([], weight, ["No verified day session target."], false);
        var merged = slot.TargetAt == day;
        var live = input.Levels.Basis == "live";
        var remaining = live ? RemainingSession(input, limits) : null;
        if (live && market.Statistics.CompletedBars < 4)
            limits.Add("Provisional opening outlook: fewer than four completed 5-minute index candles.");
        if (live && market.Statistics.Reversal == true)
            limits.Add("Recent 15-minute movement broke the opening range against the opening gap.");
        var spot = input.Levels.Spot;
        foreach (var target in AnalysisCalendar.Targets(market, slot))
        {
            var samples = Paths(input, target.Count, remaining);
            if (samples.Count < MinimumSamples)
            {
                limits.Add($"{target.Label}: fewer than {MinimumSamples} complete comparable windows.");
                continue;
            }
            if (samples.Count < 30) limits.Add($"{target.Label}: limited historical sample.");
            var isDay = target.Role == "day";
            var metric = isDay ? market.Derivatives.Where(x => x.Expiry == DateOnly.FromDateTime(day.Date)).FirstOrDefault()
                : market.Derivatives.FirstOrDefault(x => x.Expiry == slot.Expiry);
            var fundamentalWeight = isDay ? 0 : weight / 100;
            var tilt = (1 - fundamentalWeight) * Technical(input, market.Statistics, target.Count == 1)
                + fundamentalWeight * fundamentals.FundamentalSignal;
            var skew = Clamp((metric?.SkewIvPoints ?? 0) / 10);
            var historicalWidth = (Quantile(samples.Select(x => x.End), .84m)
                - Quantile(samples.Select(x => x.End), .16m)) / 2;
            if (historicalWidth <= 0)
            {
                limits.Add($"{target.Label}: insufficient historical return dispersion.");
                continue;
            }
            var volScale = metric?.ImpliedMove is > 0
                ? Math.Clamp(metric.ImpliedMove.Value / spot / historicalWidth, 0.6m, 1.8m) : 1m;
            if (metric?.ImpliedMove is not > 0) limits.Add($"{target.Label}: historical width; no matching implied move.");
            var scale = (1 + volScale) / 2;
            if (market.Statistics.RealisedVolPct is > 0)
            {
                var current = market.Statistics.RealisedVolPct.Value / 100 / (decimal)Math.Sqrt(252);
                var sessions = target.Count - 1m;
                if (live && input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(day.Date))?.OpenTime is { } open)
                    sessions += (decimal)((day - input.Cutoff).TotalMinutes / (day.TimeOfDay - open.ToTimeSpan()).TotalMinutes);
                else sessions++;
                var recentScale = current * (decimal)Math.Sqrt((double)sessions) / historicalWidth;
                scale = .8m * scale + .2m * Math.Clamp(recentScale, .6m, 1.8m);
            }
            var median = Quantile(samples.Select(x => x.End), .5m);
            var center = Math.Clamp(median, -historicalWidth, historicalWidth) * .35m + tilt * historicalWidth * .65m;
            var cases = new List<RangeCase>();
            foreach (var (id, portion, bias) in new[] { ("base", .8m, 0m), ("down", .9m, -.25m), ("up", .9m, .25m) })
            {
                var middle = center + bias * historicalWidth;
                decimal Project(decimal value) => decimal.Round(spot * (1 + value), 2);
                var lowerScale = scale * (1 + .15m * skew);
                var upperScale = scale * (1 - .15m * skew);
                var low = Project(middle + (Quantile(samples.Select(x => x.End), 1 - portion) - median) * lowerScale);
                var high = Project(middle + (Quantile(samples.Select(x => x.End), portion) - median) * upperScale);
                var pathLow = Math.Min(Math.Min(spot, low), Project(Quantile(samples.Select(x => x.Low), 1 - portion) * lowerScale));
                var pathHigh = Math.Max(Math.Max(spot, high), Project(Quantile(samples.Select(x => x.High), portion) * upperScale));
                if (target.Role == "expiry" && groups.Count > 0)
                {
                    pathLow = Math.Min(pathLow, groups[0].Cases.Min(x => x.Outlook.Travel.Low));
                    pathHigh = Math.Max(pathHigh, groups[0].Cases.Max(x => x.Outlook.Travel.High));
                }
                if (pathLow <= 0 || high <= low || pathHigh <= pathLow) continue;
                var neutralZone = historicalWidth * .20m;
                var direction = Math.Abs(middle) <= neutralZone ? "Neutral" : middle > 0 ? "Bullish" : "Bearish";
                cases.Add(new(id, new(target.Role, target.Label, target.At, new(pathLow, pathHigh), new(low, high),
                    direction, samples.Count)));
            }
            var adverse = -Quantile(samples.Select(x => x.Low), .2m) * spot;
            if (cases.Any(x => x.Id == "base")) groups.Add(new(target.Role, cases.ToArray(), adverse));
            else limits.Add($"{target.Label}: invalid or degenerate interval.");
        }
        return new(groups.ToArray(), weight, limits.Distinct().ToArray(),
            slot.Expiry != null && groups.Count == (merged ? 1 : 2));
    }
}
