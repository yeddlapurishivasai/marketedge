namespace MarketEdge.Api.Services.Scalping;

public sealed record ScalpSignal(string Source, string Setup, int Direction, decimal Mean, decimal Stop, string Snapshot)
{
    public decimal TargetFrom(decimal entry, decimal minimumPoints) =>
        entry + Direction * Math.Max(2 * Math.Abs(entry - Stop), minimumPoints);
}
public sealed record ClosedScalp(string Source, string Side, DateTimeOffset EntryTime, DateTimeOffset ExitTime,
    decimal Points, string Reason);

public static partial class ScalpSignals
{
    internal const int FirstMinute = 15, LastBreakMinute = 255;
    internal const decimal NiftyEmaBuffer = 3m;
    internal const decimal NiftyMinimumTarget = 60m;
    private const int LastEmaMinute = 225;
    private sealed record Frame(MinuteBar Bar, decimal Mean, decimal Ema9, decimal Ema21, decimal Ema40);

    public static decimal Distance(string market, decimal sessionOpen, decimal niftyPoints) => market switch
    {
        "india" => niftyPoints,
        "us" => Math.Round(niftyPoints * sessionOpen / 25_000m, 2, MidpointRounding.AwayFromZero),
        _ => throw new ArgumentOutOfRangeException(nameof(market))
    };

    public static ScalpSignal? Detect(string market, IReadOnlyList<decimal> priorCloses,
        IReadOnlyList<MinuteBar> bars, IReadOnlyList<ClosedScalp>? closed = null, decimal emaBuffer = NiftyEmaBuffer,
        decimal minimumTarget = NiftyMinimumTarget)
    {
        int n = bars.Count;
        if (n is < FirstMinute or > LastBreakMinute || priorCloses.Count < 40 ||
            market is not ("india" or "us")) return null;
        // Use the same canonical exchange clock as feed verification, including on Linux
        // images that provide Asia/Kolkata but not the Windows mapping's Asia/Calcutta.
        var open = TimeZoneInfo.ConvertTime(bars[0].Start, PortfolioService.ExchangeZone(market));
        if (open.TimeOfDay != new TimeSpan(9, market == "india" ? 15 : 30, 0)) return null;

        for (int i = 0; i < n; i++)
        {
            var b = bars[i];
            if (b.Start != open.AddMinutes(i) || b.Low <= 0 || b.Low > Math.Min(b.Open, b.Close) ||
                b.High < Math.Max(b.Open, b.Close)) return null;
        }
        if (priorCloses.Any(c => c <= 0)) return null;

        decimal Scale(decimal points) => Distance(market, bars[0].Open, points);
        var five = Frames(priorCloses, bars);
        var current = five[^1];
        int direction = Math.Sign(current.Bar.Close - current.Mean);
        if (direction == 0) return null;

        decimal noise = ScalpPatterns.Noise(bars, n);
        var candles = ScalpPatterns.Candles(bars, n, direction, noise);
        var hits = ConfirmedBreaks(bars, five, direction, noise, candles.Count > 0);
        decimal buffer = Scale(2);
        decimal anchor = direction == 1 ? bars[^1].Low : bars[^1].High;
        decimal stop = anchor - direction * buffer;
        decimal risk = direction * (bars[^1].Close - stop);
        ScalpSignal candidate;
        if (hits.Count > 0 && direction * (bars[^1].Close - current.Mean) > 0 &&
            risk >= buffer && risk <= Scale(25))
        {
            string setup = string.Join("; ", hits.Select(hit => hit.Name).Distinct());
            candidate = new("breakout", setup, direction, current.Mean, stop, "");
        }
        else
        {
            if (n % 5 != 0 || n > LastEmaMinute) return null;
            string setup = Pullback(five[^2], current, direction, market == "india" ? emaBuffer : 0m);
            if (setup.Length == 0) return null;
            hits.Clear();
            candidate = new("ema", setup, direction, current.Mean, current.Mean - direction * buffer, "");
        }
        // Like research signals(), classification is independent of the portfolio.
        // Only the blinded review snapshot needs already-closed trades.
        if (closed == null) return candidate;
        var asOf = open.AddMinutes(n);
        var prior = closed.Where(t => t.EntryTime >= open && t.ExitTime >= t.EntryTime && t.ExitTime <= asOf)
            .OrderBy(t => t.ExitTime).ToArray();
        return candidate with { Snapshot = Snapshot(candidate, market, open, bars, five, prior, hits, candles, noise,
            market == "india" ? minimumTarget : 0m) };
    }

    private static Frame[] Frames(IReadOnlyList<decimal> closes, IReadOnlyList<MinuteBar> bars)
    {
        static decimal Update(decimal value, decimal close, int period) => value + 2 * (close - value) / (period + 1);
        decimal Seed(int period)
        {
            decimal ema = closes.Take(period).Average();
            for (int i = period; i < closes.Count; i++) ema = Update(ema, closes[i], period);
            return ema;
        }

        decimal fast = Seed(9), middle = Seed(21), slow = Seed(40), total = 0;
        var frames = new Frame[bars.Count / 5];
        for (int i = 0; i < frames.Length; i++)
        {
            int start = 5 * i;
            var first = bars[start];
            decimal high = first.High, low = first.Low, close = bars[start + 4].Close;
            for (int j = start + 1; j < start + 5; j++)
            {
                high = Math.Max(high, bars[j].High);
                low = Math.Min(low, bars[j].Low);
            }
            total += high + low + close;
            fast = Update(fast, close, 9);
            middle = Update(middle, close, 21);
            slow = Update(slow, close, 40);
            frames[i] = new(new(first.Start, first.Open, high, low, close),
                total / (3 * (i + 1)), fast, middle, slow);
        }
        return frames;
    }

    private static string Pullback(Frame previous, Frame current, int d, decimal emaBuffer)
    {
        decimal prior = previous.Bar.Close;
        if (d * (current.Ema9 - current.Ema21) <= 0 || d * (current.Ema21 - current.Ema40) <= 0 ||
            d * (prior - previous.Mean) <= 0) return "";

        var levels = new List<string>(3);
        void Check(string name, decimal old, decimal now, decimal tolerance)
        {
            if (d * (prior - old) <= 0 || d * (current.Bar.Close - now) <= 0) return;
            var gap = d == 1 ? current.Bar.Low - now : now - current.Bar.High;
            if (gap <= 0) levels.Add(name);
            else if (gap <= tolerance)
                levels.Add(FormattableString.Invariant($"{name} (near {decimal.Round(gap, 2):0.00} pts)"));
        }
        Check("EMA9", previous.Ema9, current.Ema9, emaBuffer);
        Check("EMA21", previous.Ema21, current.Ema21, emaBuffer);
        Check("VWAP", previous.Mean, current.Mean, 0m);
        return string.Join('+', levels);
    }

    private static List<ChartBreak> ConfirmedBreaks(IReadOnlyList<MinuteBar> bars, Frame[] five, int d,
        decimal noise, bool confirmed)
    {
        int n = bars.Count;
        var hits = ScalpPatterns.Charts(bars, n, d, noise);
        if (d == 1) return hits;
        if (!confirmed)
        {
            hits.RemoveAll(hit => hit.Name == "Double top");
            return hits;
        }

        // Reconstruct only the still-pending double tops. A prior confirmation consumes them
        // even if that earlier signal's risk was invalid or its review was vetoed.
        for (int i = n - 1; i >= Math.Max(FirstMinute, n - 2); i--)
        {
            var frame = five[i / 5 - 1];
            if (frame.Bar.Close >= frame.Mean) break;
            decimal unit = ScalpPatterns.Noise(bars, i);
            if (ScalpPatterns.Candles(bars, i, d, unit).Count > 0) break;
            foreach (var hit in ScalpPatterns.Charts(bars, i, d, unit))
                if (hit.Name == "Double top") hits.Insert(0, hit);
        }
        return hits;
    }
}
