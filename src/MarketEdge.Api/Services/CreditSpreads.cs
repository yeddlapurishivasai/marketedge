using MarketEdge.Api.Models;
using static MarketEdge.Api.Services.IndexLevelCalculator;

namespace MarketEdge.Api.Services;

internal static class CreditSpreads
{
    private sealed record Scenario(decimal Spot, TimeSpan Remaining, decimal ShortShock = 0,
        decimal HedgeShock = 0, bool Stress = false);
    private sealed record Leg(DerivativeBook Book, decimal Delta, decimal[] BuyBack, decimal[] SellBack);
    private sealed record Candidate(SpreadEstimate Estimate, decimal Spread, long Depth);

    internal static SpreadSide Select(AnalysisInputs input, AnalysisSlot slot, PricedExpiry priced,
        OptionsSettings settings, string side, RangeOutlook calculated, RangeOutlook ai, FuturesExit exit)
    {
        SpreadSide Missing(string reason) => new(side, null, reason);
        var spot = input.Levels.Spot;
        var today = DateOnly.FromDateTime(input.Cutoff.Date);
        var carry = exit.CandleMinutes == 15;
        if (side is not ("CE" or "PE") || exit.CandleMinutes is not (5 or 15)
            || input.Levels.Basis != "live" || input.DayTarget is not { } day || day.Date != input.Cutoff.Date
            || day - input.Cutoff <= TimeSpan.FromMinutes(30) || !SessionClose(input, day)
            || slot.Expiry is not { } expiry || priced.Metrics.Expiry != expiry || slot.TargetAt is not { } end
            || end.Date != expiry.ToDateTime(TimeOnly.MinValue) || end < day || carry && end == day
            || end - input.Cutoff > TimeSpan.FromDays(366) || !SessionClose(input, end)
            || (carry ? end : day) - exit.ExitBy != TimeSpan.FromMinutes(15))
            return Missing("No live entry window or verified expiry and exit time.");

        var role = carry ? "expiry" : end == day ? "day-expiry" : "day";
        bool Valid(RangeOutlook outlook) => outlook.Role == role && outlook.TargetAt == (carry ? end : day)
            && outlook.Travel.Low > 0 && outlook.Travel.Low <= spot && outlook.Travel.High >= spot
            && outlook.Travel.High <= 1_000_000_000 && outlook.Travel.Low <= outlook.Close.Low
            && outlook.Close.Low < outlook.Close.High && outlook.Close.High <= outlook.Travel.High;
        if (!Valid(calculated) || !Valid(ai)) return Missing("Both travel and close forecasts required for this horizon.");
        if (settings.RiskFreeRate is not (>= -0.05m and <= 1) || settings.DividendYield is not (>= 0 and <= 1))
            return Missing("Verified rate and dividend yield required.");
        if (SpreadCosts.Resolve(input.IndexCode, today, expiry, settings) is not { } fees)
            return Missing("Missing, expired or invalid charge schedule or override.");

        var future = OptionPricing.CoveringFuture(input, expiry);
        if (future == null || future.Symbol != input.StopFuture || future.Symbol != exit.Symbol
            || future.Expiry != exit.Expiry || OptionPricing.FuturePrice(input, future) is not { } price)
            return Missing("No synchronized covering future for this stop.");
        var sign = side == "CE" ? 1 : -1;
        var level = sign == 1 ? exit.Upper : exit.Lower;
        if (level is <= 0 or > 1_000_000_000 || level % future.TickSize != 0 || sign * (level - price) <= 0)
            return Missing("Stop invalid or already crossed.");
        var stop = level - (price - spot);
        var boundary = side == "PE"
            ? Math.Min(Math.Min(spot, stop), Math.Min(calculated.Travel.Low, ai.Travel.Low))
            : Math.Max(Math.Max(spot, stop), Math.Max(calculated.Travel.High, ai.Travel.High));
        var books = input.Books.ToHashSet();
        var options = priced.Options.Where(o => o.Book.Kind == side && o.Book.Expiry == expiry
            && o.Book.Strike is > 0 and <= 1_000_000_000 && sign * (o.Book.Strike - boundary) > 0
            && books.Contains(o.Book) && OptionPricing.Quote(input, o.Book) == o.Metric.Premium
            && OptionPricing.Synchronous(o.Book, future) && o.Metric.IvPct is > 0 and <= 800
            && o.Metric.Greeks is { Gamma: > 0, Vega: > 0 } g && sign * g.Delta is > 0 and <= 1)
            .OrderBy(o => sign * o.Book.Strike).Take(81).ToArray();
        if (options.Length > 80) return Missing("Quote shortlist exceeds the screening limit.");
        if (options.Length < 2) return Missing("Insufficient liquid quotes outside both forecasts and stop.");
        if (!options.Any(o => Math.Abs(o.Metric.Greeks!.Delta) <= 0.15m))
            return Missing("No eligible short with |delta| ≤ 0.15.");
        if (Overshoot(input, exit.CandleMinutes, sign) is not { } move
            || stop is <= 0 or > 1_000_000_000 || stop + sign * move is <= 0 or > 1_000_000_000)
            return Missing("Insufficient verified candle or gap history for stress.");

        var remaining = end - exit.ExitBy;
        List<Scenario> scenarios =
        [
            new(spot, remaining),
            new((calculated.Close.Low + calculated.Close.High) / 2, remaining),
            new((ai.Close.Low + ai.Close.High) / 2, remaining)
        ];
        // Absolute IV percentage-point shocks: parallel down/flat/up and adverse steepening.
        foreach (var time in new[] { end - input.Cutoff, remaining })
        foreach (var anchor in new[] { stop, stop + sign * move })
        foreach (var (sold, hedge) in new[] { (-1, -1), (0, 0), (1, 1), (2, 1) })
            scenarios.Add(new(anchor, time, sold, hedge, true));

        // Price each role once per strike, independent of the number of protective widths.
        var legs = options.Select(o => Reprice(o, scenarios, settings)).ToArray();
        var candidates = new List<Candidate>();
        var matched = false;
        foreach (var sold in legs.Where(l => l.Delta <= 0.15m))
        foreach (var hedge in legs)
        {
            var width = sign * (hedge.Book.Strike - sold.Book.Strike);
            if (width <= 0 || sold.Book.Symbol == hedge.Book.Symbol || sold.Book.LotSize != hedge.Book.LotSize
                || !OptionPricing.Synchronous(sold.Book, hedge.Book, future)) continue;
            var credit = sold.Book.Bid!.Value - hedge.Book.Ask!.Value;
            if (credit <= 0 || credit >= width) continue;
            matched = true;
            if (Evaluate(sold, hedge, credit, width, scenarios, fees) is { } candidate) candidates.Add(candidate);
        }
        if (!matched) return Missing("No synchronized equal-lot hedge with valid bid/ask credit.");
        var best = candidates.OrderByDescending(c => c.Estimate.RewardRisk).ThenBy(c => c.Estimate.MaxLoss)
            .ThenBy(c => c.Spread).ThenByDescending(c => c.Depth)
            .ThenBy(c => c.Estimate.Sell).ThenBy(c => c.Estimate.Buy).FirstOrDefault();
        return best == null ? Missing("No positive net reward covering stressed loss (minimum 1:1).")
            : new(side, best.Estimate, null);
    }

    private static Leg Reprice(PricedOption option, List<Scenario> scenarios, OptionsSettings settings)
    {
        var book = option.Book;
        var buy = new decimal[scenarios.Count];
        var sell = new decimal[scenarios.Count];
        for (var i = 0; i < scenarios.Count; i++)
        {
            var s = scenarios[i];
            decimal Fair(decimal shock) => OptionPricing.European(s.Spot, book.Strike, book.Kind, s.Remaining,
                settings.RiskFreeRate!.Value, settings.DividendYield!.Value, Math.Max(0.0001m, option.Metric.IvPct!.Value + shock));
            var crossing = (book.Ask!.Value - book.Bid!.Value) / (s.Stress ? 1 : 2);
            buy[i] = Math.Max(book.TickSize, Fair(s.ShortShock) + crossing);
            sell[i] = Math.Max(0, Fair(s.HedgeShock) - crossing);
        }
        return new(book, Math.Abs(option.Metric.Greeks!.Delta), buy, sell);
    }

    internal static bool Qualifies(decimal reward, decimal loss) => loss >= 0.01m && reward >= loss;

    private static Candidate? Evaluate(Leg sold, Leg hedge, decimal credit, decimal width,
        List<Scenario> scenarios, SpreadCosts fees)
    {
        var a = sold.Book;
        var b = hedge.Book;
        var lot = a.LotSize;
        var sell = a.Bid!.Value * lot;
        var buy = b.Ask!.Value * lot;
        decimal reward = decimal.MaxValue, loss = 0, estimatedCosts = 0;
        for (var i = 0; i < scenarios.Count; i++)
        {
            var buyBack = sold.BuyBack[i] * lot;
            var hedgeSale = hedge.SellBack[i] * lot;
            if (hedgeSale > buyBack) return null;
            var execution = (a.TickSize + b.TickSize) * lot * (scenarios[i].Stress ? 2 : 1);
            var costs = fees.RoundTrip(sell, buy, buyBack, hedgeSale) + execution;
            var pnl = credit * lot - (buyBack - hedgeSale) - costs;
            if (scenarios[i].Stress) loss = Math.Max(loss, -pnl);
            else if (pnl < reward) (reward, estimatedCosts) = (pnl, costs);
        }
        if (!Qualifies(reward, loss)) return null;
        var maximum = (width - credit) * lot + fees.Settlement(sell, buy, 0);
        var estimate = new SpreadEstimate(a.Symbol, a.Strike, b.Symbol, b.Strike, lot, credit * lot - estimatedCosts,
            reward, loss, reward / loss, maximum, estimatedCosts,
            $"BSM stress v1 · {fees.Version} · expiry costs at hedge strike; deeper exercise may cost more.");
        return new(estimate, a.Ask!.Value - a.Bid.Value + b.Ask.Value - b.Bid!.Value,
            Math.Min(a.BidSize!.Value, b.AskSize!.Value));
    }

    private static bool SessionClose(AnalysisInputs input, DateTimeOffset time) =>
        input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(time.Date)) is { } session
        && AnalysisCalendar.HasHours(session) && session.CloseTime == TimeOnly.FromDateTime(time.DateTime);

    private static decimal? Overshoot(AnalysisInputs input, int minutes, int sign)
    {
        var interval = TimeSpan.FromMinutes(minutes);
        var today = DateOnly.FromDateTime(input.Cutoff.Date);
        var sessions = input.Sessions.Where(p => p.Key <= today && AnalysisCalendar.HasHours(p.Value))
            .OrderBy(p => p.Key).TakeLast(21).ToDictionary();
        var bars = (minutes == 5 ? input.Future5 : input.Future15)
            .Where(b => input.Cutoff - b.At >= interval && ValidBar(b)
                && sessions.TryGetValue(DateOnly.FromDateTime(b.At.Date), out var session)
                && b.At.TimeOfDay >= session.OpenTime!.Value.ToTimeSpan()
                && b.At.TimeOfDay + interval <= session.CloseTime!.Value.ToTimeSpan()
                && (b.At.TimeOfDay - session.OpenTime.Value.ToTimeSpan()).Ticks % interval.Ticks == 0)
            .OrderBy(b => b.At).ToArray();
        var moves = bars.Zip(bars.Skip(1))
            .Where(p => p.First.At.Date == p.Second.At.Date && p.Second.At - p.First.At == interval)
            .Select(p => Math.Max(0, sign == 1 ? p.Second.High - p.First.Close : p.First.Close - p.Second.Low))
            .ToArray();
        if (moves.Length < 15) return null;
        var overshoot = P90(moves);
        if (overshoot <= 0) return null;
        var adverse = overshoot + input.Levels.Spot * 0.0005m; // Five bps adverse basis drift.
        if (minutes == 5) return adverse;

        // Only adjacent, fully closed trading sessions. Never treat missing dates as holidays.
        var daily = input.Daily.Where(b => b.At.Date < input.Cutoff.Date && ValidBar(b))
            .GroupBy(b => DateOnly.FromDateTime(b.At.Date)).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());
        var gaps = new List<decimal>();
        var dates = sessions.Keys.Where(d => d < today).Order().ToArray();
        foreach (var (prev, next) in dates.Zip(dates.Skip(1)))
        {
            var days = next.DayNumber - prev.DayNumber;
            if (days > 10 || !daily.TryGetValue(prev, out var a) || !daily.TryGetValue(next, out var b)
                || b.Open is not { } open || !Enumerable.Range(1, days - 1).All(i =>
                    input.Sessions.GetValueOrDefault(prev.AddDays(i)) is { IsTradingDay: false })) continue;
            gaps.Add(Math.Abs(open / a.Close - 1) * input.Levels.Spot);
        }
        return gaps.Count < 5 ? null : adverse + P90(gaps);
    }

    private static bool ValidBar(Bar b) => b.Low >= 0.000001m && b.High <= 1_000_000_000
        && b.Close >= b.Low && b.Close <= b.High && (b.Open == null || b.Open >= b.Low && b.Open <= b.High);

    private static decimal P90(IReadOnlyCollection<decimal> values) =>
        values.Order().ElementAt((int)Math.Ceiling(values.Count * 0.9) - 1);
}
