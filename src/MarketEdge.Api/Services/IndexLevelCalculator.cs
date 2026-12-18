using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal static class IndexLevelCalculator
{
    internal sealed record Bar(DateTimeOffset At, decimal High, decimal Low, decimal Close, decimal? Open = null);
    internal sealed record Contract(string Key, uint Token, DateOnly Expiry, decimal Strike, bool Call, bool Monthly);
    internal sealed record Interest(uint Token, DateTimeOffset ObservedAt, long Quantity);

    internal static ChartLevels Chart(string timeframe, IEnumerable<Bar> bars, decimal spot)
    {
        var sample = bars.TakeLast(60).ToArray();
        if (sample.Length == 0) return new(timeframe, null, null, null, 0);
        var last = sample[^1];
        var pivot = (last.High + last.Low + last.Close) / 3;
        var prices = new List<decimal> { last.High, last.Low, 2 * pivot - last.High, 2 * pivot - last.Low };
        if (sample.Length >= 20)
        {
            prices.Add(sample.TakeLast(20).Min(b => b.Low));
            prices.Add(sample.TakeLast(20).Max(b => b.High));
        }
        for (var i = 2; i < sample.Length - 2; i++)
        {
            var window = sample.Skip(i - 2).Take(5);
            if (sample[i].Low == window.Min(b => b.Low)) prices.Add(sample[i].Low);
            if (sample[i].High == window.Max(b => b.High)) prices.Add(sample[i].High);
        }
        return new(timeframe, prices.Where(p => p > 0 && p < spot).Max(p => (decimal?)p),
            prices.Where(p => p > spot).Min(p => (decimal?)p), last.At, sample.Length);
    }

    internal static IEnumerable<Bar> Weeks(IEnumerable<Bar> daily, DateOnly today,
        IReadOnlyDictionary<DateOnly, OptionsExchangeSession> sessions)
    {
        static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        foreach (var week in daily.GroupBy(bar => Monday(DateOnly.FromDateTime(bar.At.Date))))
        {
            var last = week.Last();
            // A week in progress is only complete if every remaining day is a verified closure.
            if (week.Key == Monday(today))
            {
                var end = week.Key.AddDays(6);
                var day = DateOnly.FromDateTime(last.At.Date).AddDays(1);
                while (day <= end && sessions.TryGetValue(day, out var session) && !session.IsTradingDay)
                    day = day.AddDays(1);
                if (day <= end) continue;
            }
            yield return new(last.At, week.Max(b => b.High), week.Min(b => b.Low), last.Close, week.First().Open);
        }
    }

    internal static Contract[] SelectExpiries(List<Contract> contracts, DateOnly today, List<string> warnings,
        out DateOnly?[] dates)
    {
        dates = AnalysisCalendar.ListedDates(contracts, today, warnings);
        var selected = dates.ToHashSet();
        var result = contracts.Where(x => selected.Contains(x.Expiry)).OrderBy(x => x.Expiry).ToArray();
        if (result.DistinctBy(x => (x.Expiry, x.Strike, x.Call)).Count() != result.Length ||
            result.DistinctBy(x => x.Key).Count() != result.Length)
            throw KiteRead.Unavailable();
        return result;
    }

    internal static List<OptionExpiryLevels> Options(Contract[] contracts, Dictionary<string, Interest> quotes,
        decimal spot, Func<DateTimeOffset, bool> eligible, List<string> warnings)
    {
        var result = new List<OptionExpiryLevels>();
        var missing = 0;
        foreach (var group in contracts.GroupBy(c => c.Expiry))
        {
            var calls = new List<OiPeak>();
            var puts = new List<OiPeak>();
            foreach (var c in group)
            {
                if (!quotes.TryGetValue(c.Key, out var q) || q.Token != c.Token || !eligible(q.ObservedAt))
                {
                    missing++;
                    continue;
                }
                if (q.Quantity > 0) (c.Call ? calls : puts).Add(new(c.Strike, q.Quantity));
            }
            static OiPeak? Strongest(IEnumerable<OiPeak> side) =>
                side.OrderByDescending(x => x.OpenInterest).ThenBy(x => x.Strike).FirstOrDefault();
            result.Add(new(group.Key, result.Count == 0, group.Any(x => x.Monthly),
                Strongest(puts.Where(x => x.Strike < spot))?.Strike,
                Strongest(calls.Where(x => x.Strike > spot))?.Strike,
                Strongest(calls), Strongest(puts)));
        }
        if (missing > 0) warnings.Add($"{missing} contracts lacked usable open interest. OI levels and peaks use available data only.");
        return result;
    }
}
