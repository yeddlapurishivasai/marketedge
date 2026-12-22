using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MarketEdge.Api.Services.Scalping;

public static partial class ScalpSignals
{
    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Match round(float(value), digits) and the trailing .0 in the compact Python payload.
    // Only presentation crosses the decimal/binary boundary, never the detector.
    private static decimal Rounded(decimal value, int digits = 3)
    {
        var text = ((double)value).ToString(digits == 2 ? "F2" : "F3", CultureInfo.InvariantCulture);
        return decimal.Parse(text.TrimEnd('0'), CultureInfo.InvariantCulture) + 0.0m;
    }

    private static string Snapshot(ScalpSignal candidate, string market, DateTimeOffset open,
        IReadOnlyList<MinuteBar> bars, Frame[] five, ClosedScalp[] prior, List<ChartBreak> hits,
        List<string> candles, decimal noise, ScalpTargetRule targetRule, (decimal Loss, decimal Profit) limits,
        decimal? displacement, decimal tolerance)
    {
        int n = bars.Count, k = five.Length * 5;
        decimal shift = bars[0].Open - 25_000;
        decimal reference = bars[^1].Close;
        decimal risk = candidate.Direction * (reference - candidate.Stop);
        decimal net = prior.Sum(t => t.Points);
        decimal lossRoom = limits.Loss + net;
        decimal profitRoom = limits.Profit - net;
        decimal effective = Math.Min(risk, lossRoom);

        string Time(DateTimeOffset at) => at.ToOffset(open.Offset).ToString("HH:mm", CultureInfo.InvariantCulture);
        string Stamp(int minute) => Time(open.AddMinutes(minute));
        decimal Price(decimal value, int digits = 3) => Rounded(value - shift, digits);
        decimal[] Encode(MinuteBar bar, int digits = 2) =>
            [Price(bar.Open, digits), Price(bar.High, digits), Price(bar.Low, digits), Price(bar.Close, digits)];

        var history = five.Select((frame, i) => new object[]
        {
            Encode(frame.Bar),
            new[] { Price(frame.Ema9, 2), Price(frame.Ema21, 2), Price(frame.Ema40, 2) },
            Enumerable.Range(5 * i, 5).Select(j => Encode(bars[j]))
        });
        var previous = prior.Select(t => new
        {
            source = t.Source is "ema" or "mean" or "breakout" ? t.Source : "other",
            side = t.Side is "CALL" or "PUT" ? t.Side : "other",
            entry_time = Time(t.EntryTime),
            exit_bar_end = Time(t.ExitTime),
            points = Rounded(t.Points),
            reason = t.Reason is "stop" or "target" or "daily_loss" or "daily_profit" or "square_off"
                ? t.Reason : "other"
        });
        var charts = hits.Select(p => new
        {
            name = p.Name,
            level = Price(p.Level),
            start = Stamp(p.Start),
            broke = Stamp(p.Minute)
        });

        var fixedTarget = targetRule == ScalpTargetRule.Fixed50;
        var payload = new Dictionary<string, object>
        {
            ["opening_range_high"] = Price(five.Take(3).Max(row => row.Bar.High), 2),
            ["opening_range_low"] = Price(five.Take(3).Min(row => row.Bar.Low), 2),
            ["history"] = history,
            [market == "india" ? "asof_ist" : "asof_et"] = Stamp(n),
            ["session_mean"] = Price(candidate.Mean, 2),
            ["last_close"] = Price(reference),
            ["eligible"] = candidate.Direction == 1 ? "CALL" : "PUT",
            ["entries_so_far"] = prior.Length,
            ["closed_points"] = Rounded(net),
            [market == "india" ? "bias_asof_ist" : "bias_asof_et"] = Stamp(k),
            ["trailing_1m"] = bars.Skip(k).Select(b => Encode(b, 3)),
            ["previous_closed"] = previous,
            ["source"] = candidate.Source,
            ["setup"] = candidate.Setup,
            ["chart_breaks"] = charts,
            ["candle_patterns"] = candles,
            ["entry_reference"] = Price(reference),
            ["stop"] = Price(candidate.Stop),
            [fixedTarget ? "target_reference" : "target_2r_reference"] =
                Price(candidate.TargetFrom(reference, fixedTarget ? targetRule : ScalpTargetRule.TwoR)),
            ["risk_at_close"] = Rounded(risk),
            ["median_prior_14_ranges"] = Rounded(noise),
            ["effective_stop_distance"] = Rounded(effective),
            ["stop_inside_noise"] = effective < noise,
            ["already_down_25"] = net <= Distance(market, bars[0].Open, -25),
            ["daily_loss_room"] = Rounded(lossRoom),
            ["daily_profit_room"] = Rounded(profitRoom)
        };
        if (fixedTarget) payload["fixed_target_points"] = Rounded(NiftyTargetPoints);
        if (targetRule == ScalpTargetRule.TwoRWithFloor)
        {
            payload["minimum_target_points"] = Rounded(LegacyNiftyFloor);
            payload["target_reference"] = Price(candidate.TargetFrom(reference, targetRule));
        }
        if (displacement.HasValue)
        {
            payload["pullback_displacement_points"] = Rounded(displacement.Value);
            payload["ema_tolerance_points"] = Rounded(tolerance);
        }
        return JsonSerializer.Serialize(payload, SnapshotJson);
    }
}
