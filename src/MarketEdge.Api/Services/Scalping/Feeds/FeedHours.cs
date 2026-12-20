namespace MarketEdge.Api.Services.Scalping;

internal readonly record struct FeedHours(DateTimeOffset Open, DateTimeOffset Close)
{
    // Regular sessions only. NSE CMTR/65587, 71775 (including the Maharashtra election
    // closure), budget sessions 65729 and 72349; Nasdaq US holiday and early-close schedule.
    // Do not extrapolate another year's schedule or treat Muhurat trading as a regular day.
    private static bool Trades(string market, DateOnly day, IConfiguration? config)
    {
        var date = day.Month * 100 + day.Day;
        // Beyond the published calendar, require an explicit exchange-confirmed entry for
        // every weekday crossed, including holidays between a session and its warm-up.
        if (market == "india" && day.Year > 2026)
        {
            var key = FormattableString.Invariant($"Portfolios:Scalping:NseCalendar:{day:yyyy-MM-dd}");
            return config?[key] switch
            {
                "regular" => true,
                "closed" => false,
                null when day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday => false,
                _ => throw new PortfolioError(409, $"Verify and configure {key} as regular or closed.")
            };
        }
        if (market == "india" && day.Year is 2025 or 2026 && date == 201) return true;
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        return (market, day.Year) switch
        {
            ("india" or "us", 2024) when date == 1231 => true, // First 2025 warm-up.
            ("india", 2025) => date is not (226 or 314 or 331 or 410 or 414 or 418 or 501 or 815
                or 827 or 1002 or 1021 or 1022 or 1105 or 1225),
            ("india", 2026) => date is not (115 or 126 or 303 or 326 or 331 or 403 or 414 or 501
                or 528 or 626 or 914 or 1002 or 1020 or 1110 or 1124 or 1225),
            ("us", 2025) => date is not (101 or 109 or 120 or 217 or 418 or 526 or 619 or 704 or 901 or 1127 or 1225),
            ("us", 2026) => date is not (101 or 119 or 216 or 403 or 525 or 619 or 703 or 907 or 1126 or 1225),
            ("us", 2027) => date is not (101 or 118 or 215 or 326 or 531 or 618 or 705 or 906 or 1125 or 1224),
            _ => throw new PortfolioError(409, "No verified regular exchange schedule for that date.")
        };
    }

    internal static FeedHours For(string market, DateOnly day, IConfiguration? config = null)
    {
        if (!Trades(market, day, config)) throw new PortfolioError(409, "Not a regular trading day.");
        var hours = PortfolioService.RegularHours(market, day);
        var early = market == "us" && (day.Year, day.Month, day.Day) is
            (2025, 7, 3) or (2025, 11, 28) or (2025, 12, 24) or (2026, 11, 27) or (2026, 12, 24) or (2027, 11, 26);
        return new(hours.Open, early ? hours.Open.AddMinutes(210) : hours.Close);
    }

    internal static FeedHours Previous(string market, DateOnly day, IConfiguration? config = null)
    {
        do day = day.AddDays(-1); while (!Trades(market, day, config));
        return For(market, day, config);
    }

    internal static DateOnly NiftyExpiry(DateOnly session, IConfiguration config)
    {
        if (session < new DateOnly(2025, 9, 1))
            throw new PortfolioError(409, "Historical NIFTY contract unavailable for this expiry schedule.");
        var expiry = session.AddDays(((int)DayOfWeek.Tuesday - (int)session.DayOfWeek + 7) % 7);
        while (expiry >= session && !Trades("india", expiry, config)) expiry = expiry.AddDays(-1);
        return expiry >= session ? expiry : throw new PortfolioError(409, "Cannot verify NIFTY weekly expiry.");
    }

    internal DateTimeOffset CompletedThrough(DateTimeOffset asOf)
    {
        if (asOf < Open) throw new PortfolioError(409, "The requested session has not opened.");
        return asOf >= Close ? Close : Open.AddMinutes((int)(asOf - Open).TotalMinutes);
    }

    internal void Verify(MinuteBar[] bars, DateTimeOffset end)
    {
        if ((end == Close && bars.Length != (Close - Open).TotalMinutes) ||
            (bars.Length == 0 && end > Open))
            throw new PortfolioError(409, "Full minute history is unavailable for the requested date or warm-up.");
        for (var i = 0; i < bars.Length; ++i)
        {
            var b = bars[i];
            if (b.Start != Open.AddMinutes(i) || b.Start >= end || b.Low <= 0 || b.High > 1_000_000_000 ||
                b.Low > Math.Min(b.Open, b.Close) || b.High < Math.Max(b.Open, b.Close))
                throw new PortfolioError(409, "Invalid, duplicate, missing or out-of-session minute.");
        }
    }

    internal decimal[] Seed(MinuteBar[] bars)
    {
        Verify(bars, Close);
        if (bars.Length < 200 || bars.Length % 5 != 0)
            throw new PortfolioError(409, "At least 40 prior five-minute closes are required.");
        return bars.Where((_, i) => i % 5 == 4).Select(b => b.Close).ToArray();
    }
}
