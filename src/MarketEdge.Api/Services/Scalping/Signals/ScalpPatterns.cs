namespace MarketEdge.Api.Services.Scalping;

internal sealed record ChartBreak(string Name, decimal Level, int Start, int Minute);

internal static class ScalpPatterns
{
    private readonly record struct Pivot(int Index, int Side, decimal Value);

    internal static decimal Noise(IReadOnlyList<MinuteBar> bars, int n)
    {
        Span<decimal> ranges = stackalloc decimal[14];
        for (int i = 0; i < ranges.Length; i++)
        {
            var bar = bars[n - 15 + i];
            ranges[i] = bar.High - bar.Low;
        }
        ranges.Sort();
        return Math.Max(0.05m, (ranges[6] + ranges[7]) / 2);
    }

    internal static List<string> Candles(IReadOnlyList<MinuteBar> bars, int n, int side, decimal unit)
    {
        // Mirror PUT prices so pattern geometry and thresholds are identical on both sides.
        MinuteBar Oriented(int back)
        {
            var bar = bars[n - back];
            return side == 1 ? bar : new(bar.Start, -bar.Open, -bar.Low, -bar.High, -bar.Close);
        }
        bool Strong(MinuteBar bar) => bar.Close - bar.Open >= Math.Max((bar.High - bar.Low) * 0.6m, unit / 3);

        var hits = new List<string>();
        void Add(bool match, string bullish, string bearish)
        {
            if (match) hits.Add(side == 1 ? bullish : bearish);
        }

        var z = Oriented(1);
        if (z.Close <= z.Open) return hits;
        var y = Oriented(2);
        var x = Oriented(3);
        var c = Oriented(4);
        var b = Oriented(5);
        var a = Oriented(6);
        decimal body = Math.Abs(y.Close - y.Open), spread = y.High - y.Low;
        decimal lower = Math.Min(y.Open, y.Close) - y.Low, upper = y.High - Math.Max(y.Open, y.Close);
        bool decline = x.Close < b.Close && y.Close < x.Close;
        bool priorDecline = x.Close < b.Close && x.Close < c.Close;

        Add(decline && y.Close < y.Open && z.Open <= y.Close && z.Close >= y.Open &&
            z.Close - z.Open > body && body >= unit / 5, "Bullish engulfing", "Bearish engulfing");
        Add(decline && y.Close < y.Open && z.Open <= y.Close && (y.Close + y.Open) / 2 < z.Close &&
            z.Close < y.Open && body >= unit / 2, "Piercing line", "Dark cloud cover");
        Add(decline && y.Close < y.Open && Math.Abs(y.Low - z.Low) <= unit / 5 &&
            z.Close > y.High && body >= unit / 3, "Tweezer bottom", "Tweezer top");
        Add(Strong(z) && z.Close - z.Open >= (z.High - z.Low) * 0.9m && z.Close - z.Open >= unit &&
            z.Close > Math.Max(c.High, Math.Max(x.High, y.High)),
            "Bullish marubozu breakout", "Bearish marubozu breakdown");

        if (z.Close > y.High && spread >= unit / 2 && priorDecline && y.Low < Math.Min(c.Low, x.Low))
        {
            bool pin = lower >= 2 * body && upper <= spread / 5 && lower >= spread * 0.6m;
            bool inverted = upper >= 2 * body && lower <= spread / 5 && upper >= spread * 0.6m;
            if (body <= spread / 10)
            {
                Add(pin, "Dragonfly doji confirmed", "Gravestone doji confirmed");
                Add(!pin && lower >= spread / 3 && upper >= spread / 3,
                    "Bullish long-legged doji confirmed", "Bearish long-legged doji confirmed");
            }
            else
            {
                Add(pin, "Hammer confirmed", "Shooting star confirmed");
                Add(inverted, "Inverted hammer confirmed", "Hanging man confirmed");
                Add(!pin && !inverted && body <= spread / 3 && Math.Min(upper, lower) >= spread / 4,
                    "Bullish spinning top confirmed", "Bearish spinning top confirmed");
            }
        }

        decimal downBody = x.Open - x.Close;
        if (x.Close < b.Close && downBody >= Math.Max(unit / 2, (x.High - x.Low) / 2))
        {
            bool inside = x.Close < y.Open && y.Open < y.Close && y.Close < x.Open && body < downBody / 2;
            Add(inside && z.Close > x.High, "Three inside up", "Three inside down");
            Add(body <= downBody / 3 && Math.Max(y.Open, y.Close) <= x.Close + downBody / 3 &&
                Strong(z) && z.Close > (x.Open + x.Close) / 2 && z.Close > y.High, "Morning star", "Evening star");
        }
        Add(priorDecline && x.Close < x.Open && y.Open <= x.Close && y.Close >= x.Open &&
            y.Close - y.Open > downBody && Strong(y) && z.Close > y.High, "Three outside up", "Three outside down");
        Add(c.Close < a.Close && Strong(x) && Strong(y) && Strong(z) && x.Open <= y.Open &&
            y.Open <= x.Close && x.Close < y.Close && y.Close < z.Close && y.Open <= z.Open && z.Open <= y.Close,
            "Three white soldiers", "Three black crows");
        Add(y.Close < c.Close && body >= unit / 2 && y.Close < y.Open && y.Close < z.Open &&
            z.Close < y.Open && z.Close - z.Open < body / 2, "Bullish harami", "Bearish harami");
        return hits;
    }

    private static List<Pivot> Pivots(IReadOnlyList<MinuteBar> bars, int n)
    {
        var points = new List<Pivot>();
        for (int i = Math.Max(2, n - 46); i < n - 2; i++)
        {
            var bar = bars[i];
            bool high = true, low = true;
            for (int j = i - 2; j <= i + 2; j++)
            {
                if (j == i) continue;
                high &= bar.High > bars[j].High;
                low &= bar.Low < bars[j].Low;
            }
            if (high == low) continue;
            var point = new Pivot(i, high ? 1 : -1, high ? bar.High : bar.Low);
            if (points.Count > 0 && points[^1].Side == point.Side)
            {
                if (point.Side * (point.Value - points[^1].Value) > 0) points[^1] = point;
            }
            else points.Add(point);
        }
        return points;
    }

    private static decimal Line(Pivot first, Pivot last, int index) =>
        first.Value + (last.Value - first.Value) * (index - first.Index) / (last.Index - first.Index);

    internal static List<ChartBreak> Charts(IReadOnlyList<MinuteBar> bars, int n, int side, decimal unit)
    {
        var hits = new List<ChartBreak>();
        var points = Pivots(bars, n);
        if (points.Count < 3) return hits;
        decimal tolerance = unit / 2;
        int now = n - 1;

        bool Fresh(int start, Func<int, decimal> edge)
        {
            if (side * (bars[now].Close - edge(now)) <= 0) return false;
            for (int i = start; i < now; i++)
                if (side * (bars[i].Close - edge(i)) > 0) return false;
            return true;
        }

        // Classify before shortlisting: an excluded formation still supersedes older necklines.
        ChartBreak? Neckline()
        {
            for (int end = points.Count; end > Math.Max(2, points.Count - 3); end--)
            {
                var node = points[end - 1];
                if (node.Side != -side || now - node.Index > 14) continue;
                for (int size = 5; size >= 3; size -= 2)
                {
                    if (end < size) continue;
                    var first = points[end - size];
                    var left = points[end - size + 1];
                    var right = points[end - 2];
                    decimal a = first.Value * side, b = points[end - size + 2].Value * side, c = node.Value * side;
                    decimal maximum = Math.Max(a, Math.Max(b, c));
                    if (Math.Min(left.Value * side, right.Value * side) - maximum < unit ||
                        Math.Abs(left.Value - right.Value) > unit || Math.Abs(a - c) > tolerance) continue;

                    string name;
                    if (size == 3) name = side == 1 ? "Double bottom" : "Double top";
                    else if (maximum - Math.Min(a, Math.Min(b, c)) <= tolerance)
                        name = side == 1 ? "Triple bottom" : "Triple top";
                    else if (b < Math.Min(a, c) - tolerance)
                        name = side == 1 ? "Inverse head and shoulders" : "Head and shoulders";
                    else continue;

                    decimal Edge(int i) => size == 3 ? left.Value : Line(left, right, i);
                    if (side * (Edge(now) - node.Value) >= tolerance && Fresh(node.Index, Edge))
                        return new(name, Edge(now), first.Index, n);
                }
            }
            return null;
        }

        if (Neckline() is { Name: "Triple bottom" or "Triple top" or "Double top" } hit) hits.Add(hit);
        if (side != 1 || points.Count < 6) return hits;

        int start = points[^6].Index;
        var highs = points.TakeLast(6).Where(p => p.Side == 1).ToArray();
        var lows = points.TakeLast(6).Where(p => p.Side == -1).ToArray();
        decimal Upper(int i) => Line(highs[0], highs[2], i);
        decimal Lower(int i) => Line(lows[0], lows[2], i);
        if (Math.Abs(Upper(highs[1].Index) - highs[1].Value) > tolerance ||
            Math.Abs(Lower(lows[1].Index) - lows[1].Value) > tolerance) return hits;

        decimal width = Upper(start) - Lower(start), final = Upper(now) - Lower(now);
        decimal u = Upper(now) - Upper(start), l = Lower(now) - Lower(start);
        if (Math.Min(width, final) <= 0 || Math.Max(width, final) < unit || width - final <= tolerance ||
            u >= l || l >= -tolerance || !Fresh(start, Upper)) return hits;
        for (int i = start; i < now; i++)
            if (bars[i].High > Upper(i) + tolerance || bars[i].Low < Lower(i) - tolerance) return hits;
        hits.Add(new("Falling wedge", Upper(now), start, n));
        return hits;
    }
}
