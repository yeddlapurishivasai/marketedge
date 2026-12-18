using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal static class OptionPricing
{
    private sealed record DeltaWing(decimal Iv, decimal Premium, DerivativeBook Low, DerivativeBook High);

    internal static PricedExpiry Price(AnalysisInputs input, AnalysisSlot slot, OptionsSettings settings)
    {
        var expiry = slot.Expiry ?? throw new ArgumentException("A listed expiry is required.", nameof(slot));
        var spot = input.Levels.Spot;
        var planning = input.Levels.Basis == "last-session";
        var notes = new List<string>();
        var at = planning ? ClosingTime(input) : input.Cutoff;
        var years = (slot.TargetAt - at)?.TotalDays / 365;
        var validTime = slot.TargetAt > input.Cutoff && slot.TargetAt?.Date == expiry.ToDateTime(TimeOnly.MinValue)
            && years is >= (1.0 / (365 * 1440)) and <= 1.01;
        var rateValid = settings.RiskFreeRate is >= -0.05m and <= 1;
        var calibrated = rateValid && settings.DividendYield is >= 0 and <= 1;
        if (!validTime) notes.Add("Missing, expired or near-zero time to settlement.");
        if (!calibrated) notes.Add("IV and Greeks require valid annual rate and dividend fractions.");

        var future = CoveringFuture(input, expiry);
        var futurePrice = future == null ? null : FuturePrice(input, future);
        if (future == null) notes.Add("No liquid covering future.");
        var listed = input.Books.Where(b => b.Expiry == expiry && b.Kind is "CE" or "PE"
                && b.Strike is > 0 and <= 1_000_000_000 && Matches(input.IndexCode, b))
            .GroupBy(b => b.Symbol).Where(g => g.Count() == 1).Select(g => g.Single())
            .GroupBy(b => (b.Strike, b.Kind)).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        var options = new List<PricedOption>();
        foreach (var book in listed)
        {
            if (Quote(input, book) is not { } premium) continue;
            var metric = calibrated && validTime
                ? Solve(book, premium, spot, years!.Value, (double)settings.RiskFreeRate!.Value,
                    (double)settings.DividendYield!.Value)
                : null;
            options.Add(new(book, metric ?? new(premium, null, null)));
        }

        var byStrike = options.ToDictionary(x => (x.Book.Strike, x.Book.Kind));
        var pairs = listed.GroupBy(x => x.Strike).Where(g => g.Count() == 2 && g.First().LotSize == g.Last().LotSize)
            .Select(g => g.Key).OrderBy(k => k).ToArray();
        decimal? forward = future?.Expiry == expiry ? futurePrice : null;
        if (forward == null && validTime && rateValid)
        {
            var growth = (decimal)Math.Exp((double)settings.RiskFreeRate!.Value * years!.Value);
            foreach (var strike in pairs.OrderBy(k => Math.Abs(k - spot)))
            {
                if (!byStrike.TryGetValue((strike, "CE"), out var c) || !byStrike.TryGetValue((strike, "PE"), out var p)
                    || !HasBook(c.Book) || !HasBook(p.Book) || !Synchronous(c.Book, p.Book)
                    || calibrated && (c.Metric.Greeks == null || p.Metric.Greeks == null)) continue;
                var parity = strike + (c.Metric.Premium - p.Metric.Premium) * growth;
                if (parity <= 0) continue;
                forward = parity;
                break;
            }
        }
        if (forward == null) notes.Add("No same-expiry future or liquid parity pair; ATM uses spot.");
        var atm = pairs.Length == 0 ? (decimal?)null : pairs.MinBy(k => Math.Abs(k - (forward ?? spot)));
        var call = byStrike.GetValueOrDefault((atm ?? 0, "CE"));
        var put = byStrike.GetValueOrDefault((atm ?? 0, "PE"));
        var paired = call != null && put != null && (planning || Synchronous(call.Book, put.Book));
        if (!paired) notes.Add("Missing or inconsistent liquid quotes at the listed ATM pair.");
        var straddle = paired ? call!.Metric.Premium + put!.Metric.Premium : (decimal?)null;
        var difference = paired ? call!.Metric.Premium - put!.Metric.Premium : (decimal?)null;
        var iv = paired ? (call!.Metric.IvPct + put!.Metric.IvPct) / 2 : null;
        if (paired && calibrated && validTime && iv == null) notes.Add("ATM price outside model bounds or IV did not converge.");
        var movePct = iv == null ? null : iv * (decimal)Math.Sqrt(years!.Value);
        var left = Wing(options, "PE", forward);
        var right = Wing(options, "CE", forward);
        if (left == null || right == null || !planning && !Synchronous(left.Low, left.High, right.Low, right.High))
        {
            notes.Add("No matched 25-delta wings.");
            left = right = null;
        }

        var times = options.Select(o => PriceAt(o.Book)).ToList();
        if (future != null) times.Add(PriceAt(future));
        var basis = planning ? "Last-session planning only; BBO mid or dated last trade" : "Live BBO mid";
        if (times.Count > 0) basis += $"; {times.Min():HH:mm:ss}–{times.Max():HH:mm:ss} IST";
        if (forward != null) basis += future?.Expiry == expiry ? "; same-expiry future" : "; put-call parity";
        if (calibrated)
            basis += FormattableString.Invariant($"; European spot BSM, ACT/365, continuous r={settings.RiskFreeRate:P2}, q={settings.DividendYield:P2}; per-unit spot delta");
        return new(new(expiry, atm, call?.Metric, put?.Metric, straddle, difference, forward, iv,
            spot * movePct / 100, movePct, left?.Iv - right?.Iv, left?.Premium - right?.Premium,
            future?.Symbol, future?.Expiry, futurePrice, futurePrice - spot, times.Count == 0 ? null : times.Min(),
            basis, notes.Count == 0 ? null : string.Join(" ", notes)), options);
    }

    internal static DerivativeBook? CoveringFuture(AnalysisInputs input, DateOnly expiry) =>
        input.Books.Where(b => b.Expiry >= expiry && FuturePrice(input, b) != null)
            .GroupBy(b => b.Expiry).Where(g => g.Count() == 1).MinBy(g => g.Key)?.Single();

    internal static decimal? FuturePrice(AnalysisInputs input, DerivativeBook book) =>
        book.Kind == "FUT" && AnalysisCalendar.Active(book.Expiry, input.Cutoff, input.Sessions.GetValueOrDefault(book.Expiry))
            ? Quote(input, book) : null;

    private static bool Matches(string index, DerivativeBook book)
    {
        var prefix = index switch { "NIFTY50" => "NFO:NIFTY", "SENSEX" => "BFO:SENSEX", _ => null };
        return prefix != null && book.Symbol.StartsWith(prefix, StringComparison.Ordinal)
            && book.Symbol.Length > prefix.Length && char.IsAsciiDigit(book.Symbol[prefix.Length])
            && book.Symbol.EndsWith(book.Kind, StringComparison.Ordinal);
    }

    internal static DateTimeOffset? ClosingTime(AnalysisInputs input)
    {
        var today = input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(input.Cutoff.Date));
        var time = TimeOnly.FromDateTime(input.Cutoff.DateTime);
        if (today is { IsTradingDay: true } && (!AnalysisCalendar.HasHours(today)
            || today.OpenTime <= time && time < today.CloseTime)) return null;
        var close = AnalysisCalendar.LastClose(input.Cutoff, input.Sessions);
        return close != null && (input.Levels.SpotObservedAt - close.Value).Duration() <= TimeSpan.FromMinutes(15)
            ? close : null;
    }

    private static bool HasBook(DerivativeBook book) => book.Bid > 0 && book.Ask > 0;
    private static DateTimeOffset PriceAt(DerivativeBook book) => HasBook(book) ? book.ObservedAt : book.LastTradeAt!.Value;
    internal static bool Synchronous(params DerivativeBook[] books) =>
        (books.Max(b => b.ObservedAt) - books.Min(b => b.ObservedAt)).TotalSeconds <= 5;

    internal static decimal? Quote(AnalysisInputs input, DerivativeBook book)
    {
        var future = book.Kind == "FUT";
        var spot = input.Levels.SpotObservedAt;
        if (input.Levels.Spot is < 0.000001m or > 1_000_000_000 || !Matches(input.IndexCode, book)
            || book.LotSize <= 0 || book.TickSize is < 0.000001m or > 1_000_000 || book.Volume is null
            || book.Volume < book.LotSize || book.OpenInterest is null or <= 0
            || book.LastTradeAt is not { } trade || trade > book.ObservedAt
            || book.ObservedAt > input.Cutoff || spot > input.Cutoff) return null;
        if (input.Levels.Basis == "live")
        {
            var session = input.Sessions.GetValueOrDefault(DateOnly.FromDateTime(input.Cutoff.Date));
            if (session != null && (!AnalysisCalendar.HasHours(session)
                || session.OpenTime > TimeOnly.FromDateTime(trade.DateTime)
                || session.CloseTime <= TimeOnly.FromDateTime(input.Cutoff.DateTime))) return null;
            if (spot.Date != input.Cutoff.Date || (input.Cutoff - spot).TotalSeconds > 30
                || (input.Cutoff - book.ObservedAt).TotalSeconds > 30
                || Math.Abs((book.ObservedAt - spot).TotalSeconds) > 5
                || (input.Cutoff - trade).TotalSeconds > (future ? 30 : 60)) return null;
        }
        else if (input.Levels.Basis == "last-session" && ClosingTime(input) is { } close)
        {
            if (book.ObservedAt > close.AddMinutes(15) || trade < close.AddMinutes(-15))
                return null;
            if (book.Bid is null or 0 && book.Ask is null or 0 && book.Last is > 0 and <= 1_000_000_000
                && book.Last % book.TickSize == 0) return book.Last;
        }
        else return null;

        if (!HasBook(book) || book.Bid < book.TickSize || book.Ask < book.Bid || book.Ask > 1_000_000_000
            || book.Bid % book.TickSize != 0 || book.Ask % book.TickSize != 0
            || !(book.BidSize >= book.LotSize && book.AskSize >= book.LotSize)) return null;
        var mid = (book.Bid + book.Ask) / 2;
        return book.Ask - book.Bid <= mid * (future ? 0.002m : 0.20m) ? mid : null;
    }

    // Interpolate only between nearby OTM observations; never extrapolate a missing wing.
    private static DeltaWing? Wing(List<PricedOption> options, string kind, decimal? forward)
    {
        var points = options.Where(o => o.Book.Kind == kind && o.Metric.Greeks != null
                && (kind == "PE" ? o.Book.Strike < forward : o.Book.Strike > forward))
            .Select(o => (Delta: Math.Abs(o.Metric.Greeks!.Delta), Iv: o.Metric.IvPct!.Value, o.Metric.Premium, o.Book))
            .Where(x => x.Delta is >= 0.15m and <= 0.35m).OrderBy(x => x.Delta).ToArray();
        var lo = points.LastOrDefault(x => x.Delta <= 0.25m);
        var hi = points.FirstOrDefault(x => x.Delta >= 0.25m);
        if (lo.Delta == 0 || hi.Delta == 0) return null;
        var w = hi.Delta == lo.Delta ? 0 : (0.25m - lo.Delta) / (hi.Delta - lo.Delta);
        return new(lo.Iv + w * (hi.Iv - lo.Iv), lo.Premium + w * (hi.Premium - lo.Premium), lo.Book, hi.Book);
    }

    private static OptionMetric? Solve(DerivativeBook book, decimal premium, decimal spot, double t, double r, double q)
    {
        var s = (double)spot;
        var k = (double)book.Strike;
        var sign = book.Kind == "CE" ? 1 : -1;
        var carry = Math.Exp(-q * t);
        var a = s * carry;
        var b = k * Math.Exp(-r * t);
        var bid = (double)(HasBook(book) ? book.Bid!.Value : premium);
        var ask = (double)(HasBook(book) ? book.Ask!.Value : premium);
        if (bid <= Math.Max(0, sign * (a - b)) || ask >= (sign == 1 ? a : b)) return null;
        var root = Math.Sqrt(t);
        var logForward = Math.Log(a / b);
        double Model(double sigma) => European(a, b, sign, logForward, sigma * root);
        var price = (double)premium;
        double lo = 0.000001, hi = 8;
        if (Model(lo) > price || Model(hi) < price) return null;
        for (var i = 0; i < 52; i++)
        {
            var mid = (lo + hi) / 2;
            if (Model(mid) < price) lo = mid;
            else hi = mid;
        }
        var vol = (lo + hi) / 2;
        if (Math.Abs(Model(vol) - price) > 1e-7) return null;
        var d1 = logForward / (vol * root) + vol * root / 2;
        var n1 = Cdf(sign * d1);
        var n2 = Cdf(sign * (d1 - vol * root));
        var pdf = Density(d1);
        var theta = -a * pdf * vol / (2 * root) + sign * (q * a * n1 - r * b * n2);
        var greeks = new OptionGreeks((decimal)(sign * carry * n1), (decimal)(carry * pdf / (s * vol * root)),
            (decimal)(theta / 365), (decimal)(a * pdf * root / 100), (decimal)(sign * b * t * n2 / 100));
        return greeks.Gamma > 0 && greeks.Vega > 0 && sign * greeks.Delta > 0
            ? new(premium, (decimal)(vol * 100), greeks) : null;
    }

    internal static decimal European(decimal spot, decimal strike, string kind, TimeSpan remaining,
        decimal rate, decimal yield, decimal ivPct)
    {
        var years = remaining.TotalDays / 365;
        var a = (double)spot * Math.Exp(-(double)yield * years);
        var b = (double)strike * Math.Exp(-(double)rate * years);
        var price = European(a, b, kind == "CE" ? 1 : -1, Math.Log(a / b), (double)ivPct / 100 * Math.Sqrt(years));
        return (decimal)Math.Max(0, price);
    }

    private static double European(double a, double b, int sign, double logForward, double v)
    {
        if (v == 0) return Math.Max(0, sign * (a - b));
        var d = logForward / v + v / 2;
        return sign * (a * Cdf(sign * d) - b * Cdf(sign * (d - v)));
    }

    private static double Density(double x) => Math.Exp(-0.5 * x * x) / Math.Sqrt(2 * Math.PI);

    private static double Cdf(double x)
    {
        // Integrate the normal density via its convergent positive-term series about zero.
        if (Math.Abs(x) >= 8) return x > 0 ? 1 : 0;
        var term = x;
        var sum = term;
        for (var i = 3; i <= 201; i += 2)
        {
            term *= x * x / i;
            if (sum + term == sum) break;
            sum += term;
        }
        return Math.Clamp(0.5 + Density(x) * sum, 0, 1);
    }
}
