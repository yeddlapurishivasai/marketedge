namespace MarketEdge.Api.Services.Scalping;

public enum ScalpTargetRule { TwoR, TwoRWithFloor, Fixed50 }
public enum ScalpPullbackRule { LegacyTouch, FirstReturn10 }

public sealed record ScalpSignal(string Source, string Setup, int Direction, decimal Mean, decimal Stop, string Snapshot)
{
    internal string Detail => Source == "mean" ? Setup : $"{Source}: {Setup}";

    public decimal TargetFrom(decimal entry, ScalpTargetRule rule) => entry + Direction * (rule switch
    {
        ScalpTargetRule.Fixed50 => ScalpSignals.NiftyTargetPoints,
        ScalpTargetRule.TwoRWithFloor => Math.Max(2 * Math.Abs(entry - Stop), ScalpSignals.LegacyNiftyFloor),
        ScalpTargetRule.TwoR => 2 * Math.Abs(entry - Stop),
        _ => throw new ArgumentOutOfRangeException(nameof(rule))
    });
}
public sealed record ClosedScalp(string Source, string Side, DateTimeOffset EntryTime, DateTimeOffset ExitTime,
    decimal Points, string Reason);

public static partial class ScalpSignals
{
    internal const int FirstMinute = 15, LastBreakMinute = 255;
    internal const decimal NiftyEmaBuffer = 3m;
    internal const decimal NiftyDisplacement = 10m;
    internal const decimal NiftyTargetPoints = 50m;
    internal const decimal LegacyNiftyFloor = 60m;
    internal const decimal QqqDailyLossRate = 0.003m;
    internal const decimal QqqDailyProfitRate = 0.009m;
    private const int LastEmaMinute = 225;
    private sealed record Frame(MinuteBar Bar, decimal Mean, decimal Ema9, decimal Ema21, decimal Ema40);

    public static decimal Distance(string market, decimal sessionOpen, decimal niftyPoints) => market switch
    {
        "india" => niftyPoints,
        "us" => Math.Round(niftyPoints * sessionOpen / 25_000m, 2, MidpointRounding.AwayFromZero),
        _ => throw new ArgumentOutOfRangeException(nameof(market))
    };

    internal static (decimal Loss, decimal Profit) DailyLimits(string market, decimal sessionOpen,
        decimal? qqqLossRate, decimal? qqqProfitRate)
    {
        decimal Limit(decimal? qqqRate, decimal niftyPoints) => market == "us" && qqqRate is { } rate
            ? Math.Round(sessionOpen * rate, 2, MidpointRounding.AwayFromZero)
            : Distance(market, sessionOpen, niftyPoints);
        return (Limit(qqqLossRate, 50), Limit(qqqProfitRate, 100));
    }

    public static ScalpSignal? Detect(string market, IReadOnlyList<decimal> priorCloses,
        IReadOnlyList<MinuteBar> bars, IReadOnlyList<ClosedScalp>? closed = null, decimal emaBuffer = NiftyEmaBuffer,
        ScalpTargetRule targetRule = ScalpTargetRule.Fixed50, decimal? qqqLossRate = QqqDailyLossRate,
        ScalpPullbackRule pullbackRule = ScalpPullbackRule.FirstReturn10, decimal? qqqProfitRate = QqqDailyProfitRate)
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
        decimal tolerance = market == "india" ? emaBuffer : 0m;
        decimal? displacement = pullbackRule switch
        {
            ScalpPullbackRule.LegacyTouch => null,
            ScalpPullbackRule.FirstReturn10 => Scale(NiftyDisplacement),
            _ => throw new ArgumentOutOfRangeException(nameof(pullbackRule))
        };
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
            var (source, setup) = displacement is decimal distance
                ? FirstReturn(five, direction, tolerance, distance)
                : ("ema", LegacyPullback(five[^2], current, direction, tolerance));
            if (string.IsNullOrEmpty(setup)) return null;
            hits.Clear();
            candidate = new(source, setup, direction, current.Mean, current.Mean - direction * buffer, "");
        }
        // Like research signals(), classification is independent of the portfolio.
        // Only the blinded review snapshot needs already-closed trades.
        if (closed == null) return candidate;
        var asOf = open.AddMinutes(n);
        var prior = closed.Where(t => t.EntryTime >= open && t.ExitTime >= t.EntryTime && t.ExitTime <= asOf)
            .OrderBy(t => t.ExitTime).ToArray();
        return candidate with { Snapshot = Snapshot(candidate, market, open, bars, five, prior, hits, candles, noise,
            market == "india" ? targetRule : ScalpTargetRule.TwoR,
            DailyLimits(market, bars[0].Open, qqqLossRate, qqqProfitRate), displacement, tolerance) };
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

    private static string TouchLabel(string name, decimal gap) => gap <= 0 ? name :
        FormattableString.Invariant($"{name} (near {decimal.Round(gap, 2):0.00} pts)");

    private static (string Source, string Setup) FirstReturn(Frame[] five, int d, decimal tolerance, decimal distance)
    {
        bool Aligned(Frame f) => d * (f.Ema9 - f.Ema21) > 0 && d * (f.Ema21 - f.Ema40) > 0;
        decimal Gap(Frame f, decimal level) => d == 1 ? f.Bar.Low - level : level - f.Bar.High;
        var current = five[^1];
        if (!Aligned(current)) return ("", "");

        // Reconstruct from completed bars, including contacts that lost to a breakout or were blocked.
        bool fast = false, deep = false, mean = false;
        for (int i = 0; i < five.Length - 1; i++)
        {
            var f = five[i];
            if (!Aligned(f))
            {
                fast = deep = mean = false;
                continue;
            }
            if (Gap(f, f.Ema9) <= tolerance) fast = false;
            else if (d * (f.Bar.Close - f.Ema9) >= distance) fast = deep = true;
            if (Gap(f, f.Ema21) <= tolerance) fast = deep = false;
            if (Gap(f, f.Mean) <= 0) mean = false;
            else if (d * (f.Bar.Close - f.Mean) >= distance) mean = true;
        }

        var previous = five[^2];
        var bar = current.Bar;
        decimal prior = previous.Bar.Close;
        decimal priorBias = d * (prior - previous.Mean);
        decimal gap21 = Gap(current, current.Ema21);
        if (deep && gap21 <= tolerance && priorBias > 0 && d * (prior - previous.Ema21) > 0 &&
            d * (bar.Close - current.Ema21) > 0)
            return ("ema", TouchLabel("EMA21", gap21));

        decimal range = bar.High - bar.Low;
        bool recross = priorBias <= -distance;
        if (Gap(current, current.Mean) <= 0 && (recross || mean && priorBias > 0) &&
            range > 0 && 4 * d * (bar.Close - bar.Open) >= range &&
            3 * (d == 1 ? bar.High - bar.Close : bar.Close - bar.Low) <= range)
        {
            string label = d == 1 ? "Session average bounce" : "Session average rejection";
            if (recross) label += d == 1 ? " (reclaim)" : " (failed reclaim)";
            return ("mean", label);
        }

        decimal gap9 = Gap(current, current.Ema9);
        if (fast && gap21 > tolerance && gap9 <= tolerance && priorBias > 0 &&
            d * (prior - previous.Ema9) > 0 && d * (bar.Close - current.Ema9) > 0)
            return ("ema", TouchLabel("EMA9", gap9));
        return ("", "");
    }

    private static string LegacyPullback(Frame previous, Frame current, int d, decimal emaBuffer)
    {
        decimal prior = previous.Bar.Close;
        if (d * (current.Ema9 - current.Ema21) <= 0 || d * (current.Ema21 - current.Ema40) <= 0 ||
            d * (prior - previous.Mean) <= 0) return "";

        var levels = new List<string>(3);
        void Check(string name, decimal old, decimal now, decimal tolerance)
        {
            if (d * (prior - old) <= 0 || d * (current.Bar.Close - now) <= 0) return;
            var gap = d == 1 ? current.Bar.Low - now : now - current.Bar.High;
            if (gap <= tolerance) levels.Add(TouchLabel(name, gap));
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
