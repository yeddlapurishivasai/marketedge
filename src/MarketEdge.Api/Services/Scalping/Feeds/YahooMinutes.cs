using System.Text.Json;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services.Scalping;

internal static class YahooMinutes
{
    internal static async Task<MarketHistory> FetchAsync(HttpClient http, FeedHours previous, FeedHours current,
        DateTimeOffset end, CancellationToken ct)
    {
        var url = FormattableString.Invariant(
            $"https://query1.finance.yahoo.com/v8/finance/chart/QQQ?interval=1m&includePrePost=false&period1={previous.Open.ToUnixTimeSeconds()}&period2={end.ToUnixTimeSeconds()}");
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) throw new PortfolioError(503, "Yahoo QQQ minute history is unavailable for this date.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var chart = Property(doc.RootElement, "chart");
        var results = Property(chart, "result");
        if (Property(chart, "error").ValueKind != JsonValueKind.Null || results.GetArrayLength() != 1)
            throw new PortfolioError(409, "Yahoo has no QQQ minute history for that session and warm-up.");
        var row = results[0];
        var meta = Property(row, "meta");
        if (Property(meta, "symbol").GetString() != "QQQ" || Property(meta, "dataGranularity").GetString() != "1m" ||
            Property(meta, "exchangeTimezoneName").GetString() != "America/New_York" ||
            Property(meta, "exchangeName").GetString() is not ("NGM" or "NMS" or "NCM" or "NAS") ||
            Property(meta, "instrumentType").GetString() != "ETF" || Property(meta, "currency").GetString() != "USD")
            throw new PortfolioError(409, "Yahoo QQQ symbol, interval or exchange mismatch.");
        VerifyPeriods(meta, previous, current);

        var times = Property(row, "timestamp");
        var count = times.GetArrayLength();
        var quotes = Property(Property(row, "indicators"), "quote");
        if (quotes.GetArrayLength() != 1) throw new PortfolioError(409, "Invalid QQQ quotes.");
        var fields = new[] { "open", "high", "low", "close" }.Select(f => Property(quotes[0], f)).ToArray();
        if (fields.Any(a => a.GetArrayLength() != count)) throw new PortfolioError(409, "Incomplete QQQ quotes.");
        var prior = new List<MinuteBar>();
        var today = new List<MinuteBar>();
        for (var i = 0; i < count; ++i)
        {
            var start = DateTimeOffset.FromUnixTimeSeconds(times[i].GetInt64());
            // Yahoo can append a closing quote or a newer snapshot even with period2 set.
            // Only completed minute starts in the two verified regular sessions are candles.
            if (start < previous.Open || start >= end || (start >= previous.Close && start < current.Open))
                continue;
            if (start < current.Open && today.Count != 0) throw new PortfolioError(409, "Out-of-order QQQ minutes.");
            var bars = start < current.Open ? prior : today;
            bars.Add(new(start, Price(fields[0][i]), Price(fields[1][i]), Price(fields[2][i]), Price(fields[3][i])));
        }
        var seed = previous.Seed([.. prior]);
        MinuteBar[] minutes = [.. today];
        current.Verify(minutes, end);
        if (end - current.Open > TimeSpan.FromMinutes(minutes.Length + 1))
            throw new PortfolioError(409, "Yahoo QQQ minute data is stale.");
        return new(current.Open, current.Close, seed, minutes, "yahoo");
    }

    private static void VerifyPeriods(JsonElement meta, FeedHours previous, FeedHours current)
    {
        // Yahoo returns regular-only nested arrays, or named pre/regular/post arrays.
        var periods = Property(meta, "tradingPeriods");
        if (periods.ValueKind == JsonValueKind.Object) periods = Property(periods, "regular");
        bool seenPrevious = false, seenCurrent = false;
        void Observe(JsonElement period)
        {
            var open = DateTimeOffset.FromUnixTimeSeconds(Property(period, "start").GetInt64());
            var close = DateTimeOffset.FromUnixTimeSeconds(Property(period, "end").GetInt64());
            if (open == previous.Open && close == previous.Close) seenPrevious = true;
            else if (open == current.Open && close == current.Close) seenCurrent = true;
            else if (open.UtcDateTime.Date == current.Open.UtcDateTime.Date ||
                open.UtcDateTime.Date == previous.Open.UtcDateTime.Date)
                throw new PortfolioError(409, "Yahoo and the exchange disagree about QQQ regular hours.");
        }
        if (periods.ValueKind == JsonValueKind.Array)
            foreach (var day in periods.EnumerateArray())
                foreach (var period in day.EnumerateArray()) Observe(period);
        if (Property(meta, "currentTradingPeriod") is { ValueKind: JsonValueKind.Object } latest)
            Observe(Property(latest, "regular"));
        if (!seenPrevious || !seenCurrent)
            throw new PortfolioError(409, "Yahoo QQQ regular hours are missing for the session or warm-up.");
    }
}
