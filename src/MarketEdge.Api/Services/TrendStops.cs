using MarketEdge.Api.Models;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.Services;

internal static class TrendStops
{
    private sealed record Structure(decimal? Low, decimal? High, decimal Check, bool Opening = false, bool PriorSession = false);

    internal static TargetStops[] Build(AnalysisInputs input, AnalysisSlot slot, IReadOnlyList<RangeOutlook> calculated,
        DateTimeOffset now)
    {
        var planning = input.Levels.Basis == "last-session";
        var at = planning ? OptionPricing.ClosingTime(input) : input.Cutoff;
        var book = slot.Expiry is { } expiry ? OptionPricing.CoveringFuture(input, expiry) : null;
        var price = book == null ? null : OptionPricing.FuturePrice(input, book);
        var contract = book == null ? null : new ExitContract(book.Symbol, book.Expiry, book.TickSize);
        if (planning && contract == null && input.ClosingFuture is { } listed && listed.TickSize > 0
            && input.Future5.LastOrDefault() is { } last && last.At.AddMinutes(5) == at
            && last.Close > 0 && last.Close % listed.TickSize == 0)
        {
            contract = listed;
            price = last.Close;
        }

        var validUntil = planning ? null : (DateTimeOffset?)new[] { input.Levels.SpotObservedAt,
            book?.ObservedAt ?? input.Cutoff, input.Cutoff }.Min().AddSeconds(60);
        var result = new List<TargetStops>();
        foreach (var outlook in calculated)
        {
            var carry = outlook.Role == "expiry";
            var minutes = carry ? 15 : 5;
            var deadline = outlook.TargetAt.AddMinutes(-15);
            StopSide Spot(decimal level, string code, string reason) =>
                new(level, "spot", deadline <= now ? "expired" : "missing", code, reason);
            TargetStops Fallback(string code, string reason) => new(outlook.Role, null, null, minutes,
                deadline, validUntil, Spot(outlook.Travel.Low, code, reason), Spot(outlook.Travel.High, code, reason));
            if (slot.Expiry == null || contract == null || price == null)
            {
                var issue = input.FutureIssue ?? "missing-quote";
                result.Add(Fallback(issue, issue switch
                {
                    "no-contract" => "No covering future.",
                    "stale-quote" => "Stale or out-of-sync future.",
                    "illiquid-future" => "Invalid futures book or trade.",
                    _ => "No verified futures basis."
                }));
                continue;
            }
            var prefix = input.IndexCode == "NIFTY50" ? "NFO:NIFTY" : "BFO:SENSEX";
            if (contract.Symbol != input.StopFuture || contract.Expiry < slot.Expiry ||
                !contract.Symbol.StartsWith(prefix, StringComparison.Ordinal) || !contract.Symbol.EndsWith("FUT", StringComparison.Ordinal)
                || !char.IsAsciiDigit(contract.Symbol[prefix.Length]))
            {
                result.Add(Fallback("wrong-contract", "Mismatched future or expiry."));
                continue;
            }
            if (at == null || !AnalysisCalendar.HasHours(input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(at.Value.Date))))
            {
                result.Add(Fallback("calendar", "Unverified futures session."));
                continue;
            }
            var session = input.Sessions[DateOnly.FromDateTime(at.Value.Date)];
            var open = new DateTimeOffset(at.Value.Date.Add(session.OpenTime!.Value.ToTimeSpan()), KiteRead.Ist);
            var (structure, code, reason) = carry
                ? Carry(input, at.Value, open)
                : Intraday(input, at.Value, open, planning);
            if (structure == null)
            {
                result.Add(Fallback(code, reason));
                continue;
            }
            var basis = price.Value - input.Levels.Spot;
            var tick = contract.TickSize;
            StopSide Side(bool put)
            {
                var cap = put ? outlook.Travel.Low : outlook.Travel.High;
                if ((put ? structure.Low : structure.High) is not { } raw)
                    return Spot(cap, "no-swing", "No confirmed swing on this side.");
                var level = put ? decimal.Ceiling(Math.Max(raw, cap + basis) / tick) * tick
                    : decimal.Floor(Math.Min(raw, cap + basis) / tick) * tick;
                if (level <= 0) return Spot(cap, "invalid-level", "Invalid futures boundary.");
                StopSide State(string status, string key, string? explanation) => new(level, "future", status, key, explanation);
                if (now >= deadline) return State("expired", "time-exit", "Time exit passed.");
                if (validUntil <= now) return State("stale", "snapshot-age", "Snapshot expired. Refresh.");
                bool Crossed(decimal value) => put ? value <= level : value >= level;
                if (structure.PriorSession && Crossed(price.Value))
                    return State("provisional", "gap-through", "Opened beyond prior structure; recheck after a completed bar.");
                if (!structure.PriorSession && Crossed(structure.Check))
                    return State("breached", "closed-through", $"Last {minutes}m close crossed this level.");
                if (Crossed(price.Value))
                    return State("provisional", "await-close", $"Price through level; await {minutes}m close.");
                if (planning) return State("planning", "last-session", "Revalidate during trading.");
                if (structure.Opening) return State("provisional", "opening", $"Recheck after {open.AddMinutes(20):HH:mm} IST.");
                if (carry && result.FirstOrDefault(x => x.Role == "day") is { } day)
                {
                    var shortTerm = put ? day.Put : day.Call;
                    if (shortTerm.Status == "confirmed" && (put ? level >= shortTerm.Level : level <= shortTerm.Level))
                        return State("conflict", "carry-order", "Carry boundary is not wider than intraday.");
                }
                return State("confirmed", "confirmed", null);
            }
            result.Add(new(outlook.Role, contract.Symbol, contract.Expiry, minutes, deadline, validUntil,
                Side(true), Side(false)));
        }
        return result.ToArray();
    }

    private static bool Valid(Bar bar) => bar.Low > 0 && bar.High <= 1_000_000_000
        && bar.Close >= bar.Low && bar.Close <= bar.High;

    private static Bar[] Current(IReadOnlyList<Bar> history, DateTimeOffset open, DateTimeOffset at, int minutes) =>
        history.Where(b => b.At >= open && b.At.AddMinutes(minutes) <= at).ToArray();

    private static bool Continuous(Bar[] bars, DateTimeOffset open, int minutes, int count) =>
        bars.Length > 0 && bars.Select((b, i) => Valid(b)
            && b.At == open.AddMinutes((count - bars.Length + i) * minutes)).All(x => x);

    private static decimal MeanRange(Bar[] bars) => bars.Zip(bars.Skip(1),
        (prev, b) => Math.Max(prev.Close, b.High) - Math.Min(prev.Close, b.Low)).Average();

    private static (Structure? Structure, string Code, string Reason) Intraday(AnalysisInputs input,
        DateTimeOffset at, DateTimeOffset open, bool planning)
    {
        var count = (int)((at - open).TotalMinutes / 5);
        var bars = Current(input.Future5, open, at, 5).TakeLast(13).ToArray();
        if (count == 0 && !planning)
        {
            var previous = AnalysisCalendar.LastClose(at, input.Sessions);
            var prior = input.Future5.LastOrDefault(b => b.At.AddMinutes(5) == previous);
            if (prior != null && Valid(prior) && prior.High > prior.Low)
                return (new(prior.Low, prior.High, prior.Close, true, true), "", "");
            return (null, "opening", $"Await the first close at {open.AddMinutes(5):HH:mm} IST.");
        }
        if (!Continuous(bars, open, 5, count))
            return (null, "5m-gap", "Missing or nonconsecutive 5m bars.");
        if (count < 4)
        {
            var initial = bars.Length == 1 ? bars : bars[..^1];
            var range = initial.Average(b => b.High - b.Low);
            if (range <= 0) return (null, "flat-open", "Opening range not established.");
            return (new(initial.Min(b => b.Low) - .25m * range, initial.Max(b => b.High) + .25m * range,
                bars[^1].Close, true), "", "");
        }
        if (bars.Length < 4) return (null, "short-5m", "Need four completed 5m bars.");
        var structure = bars[..^1];
        var buffer = MeanRange(structure) * .25m;
        if (buffer <= 0) return (null, "flat-5m", "No measurable 5m movement.");
        var previousBar = structure[^1];
        var chart = Chart("5m", structure, previousBar.Close);
        return (new((chart.Support ?? previousBar.Low) - buffer, (chart.Resistance ?? previousBar.High) + buffer,
            bars[^1].Close), "", "");
    }

    private static (Structure? Structure, string Code, string Reason) Carry(AnalysisInputs input,
        DateTimeOffset at, DateTimeOffset open)
    {
        const int minutes = 15;
        var count = (int)((at - open).TotalMinutes / minutes);
        var current = Current(input.Future15, open, at, minutes);
        if (count > 0 && !Continuous(current, open, minutes, count))
            return (null, "15m-gap", "Missing or nonconsecutive 15m bars.");
        var days = new List<Bar[]>();
        for (var date = DateOnly.FromDateTime(at.Date).AddDays(-1); days.Count < 5; date = date.AddDays(-1))
        {
            if (!input.Sessions.TryGetValue(date, out var session)) break;
            if (!session.IsTradingDay) continue;
            if (!AnalysisCalendar.HasHours(session)) break;
            var start = new DateTimeOffset(date.ToDateTime(session.OpenTime!.Value), KiteRead.Ist);
            var close = new DateTimeOffset(date.ToDateTime(session.CloseTime!.Value), KiteRead.Ist);
            var bars = Current(input.Future15, start, close, minutes);
            var expected = (int)((close - start).TotalMinutes / minutes);
            if (expected < 4 || bars.Length != expected || !Continuous(bars, start, minutes, expected)) break;
            days.Add(bars);
        }
        if (days.Count < 5) return (null, "carry-history", "Need five complete prior futures sessions.");

        var check = current.Length > 0 ? current[^1] : days[0][^1];
        // Keep the breach candle out of the structural levels, even before today's first 15m close.
        if (current.Length == 0) days[0] = days[0][..^1];
        var reference = current.Length > 1 ? current[^2].Close : days[0][^1].Close;
        var levels = new List<decimal>();
        foreach (var bars in days.Append(current.Length > 0 ? current[..^1] : []))
        {
            if (bars.Length == 0) continue;
            levels.Add(bars.Min(b => b.Low));
            levels.Add(bars.Max(b => b.High));
            for (var i = 2; i < bars.Length - 2; i++)
            {
                var window = bars.Skip(i - 2).Take(5);
                if (bars[i].Low == window.Min(x => x.Low)) levels.Add(bars[i].Low);
                if (bars[i].High == window.Max(x => x.High)) levels.Add(bars[i].High);
            }
        }
        var support = levels.Where(x => x < reference).Max(x => (decimal?)x);
        var resistance = levels.Where(x => x > reference).Min(x => (decimal?)x);
        var dailyRange = days.Average(b => b.Max(x => x.High) - b.Min(x => x.Low));
        var buffer = Math.Max(.5m * days.Average(MeanRange), .1m * dailyRange);
        if (buffer <= 0) return (null, "carry-structure", "No measurable multi-session movement.");
        return (new(support - buffer, resistance + buffer, check.Close, PriorSession: current.Length == 0), "", "");
    }
}
