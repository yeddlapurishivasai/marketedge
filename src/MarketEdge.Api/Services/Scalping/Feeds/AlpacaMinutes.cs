using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services.Scalping;

internal static class AlpacaMinutes
{
    private const string Settings = "Portfolios:Scalping:Alpaca";

    internal static bool Enabled(IConfiguration? config) => config?.GetValue<bool>($"{Settings}:Enabled") == true;

    internal static async Task<MarketHistory> FetchAsync(HttpClient http, IConfiguration config, IMemoryCache cache,
        FeedHours previous, FeedHours current, DateTimeOffset end, CancellationToken ct)
    {
        var key = config["APCA_API_KEY_ID"];
        var secret = config["APCA_API_SECRET_KEY"];
        if (!CredentialPart(key) || !CredentialPart(secret))
            throw new PortfolioError(503, "Alpaca market-data credentials missing or invalid");
        var feed = config[$"{Settings}:Feed"] ?? "iex";
        if (feed is not ("iex" or "sip"))
            throw new PortfolioError(503, "Alpaca feed must be iex or sip");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var seedKey = (nameof(AlpacaMinutes), feed, previous.Open);
        if (!cache.TryGetValue(seedKey, out decimal[]? seed) || seed == null)
        {
            seed = previous.Seed(await Read(previous, previous.Close));
            cache.Set(seedKey, seed, TimeSpan.FromHours(8));
        }
        MinuteBar[] minutes = end == current.Open ? [] : await Read(current, end);
        return new(current.Open, current.Close, [.. seed], minutes, $"Alpaca ({feed})");

        async Task<MinuteBar[]> Read(FeedHours hours, DateTimeOffset through)
        {
            // Alpaca's end is inclusive. Never request the candle still forming at the boundary.
            var url = FormattableString.Invariant(
                $"https://data.alpaca.markets/v2/stocks/QQQ/bars?timeframe=1Min&feed={feed}&adjustment=raw&sort=asc&limit=1000&start={hours.Open.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&end={through.AddSeconds(-1).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}");
            var rows = new List<MinuteBar>();
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            var expected = (int)(through - hours.Open).TotalMinutes;
            var next = url;
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                request.Headers.Add("APCA-API-KEY-ID", key);
                request.Headers.Add("APCA-API-SECRET-KEY", secret);
                using var response = await http.SendAsync(request, timeout.Token);
                if (!response.IsSuccessStatusCode)
                    throw new PortfolioError(503, $"Alpaca market data HTTP {(int)response.StatusCode}");
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                var root = doc.RootElement;
                if (Property(root, "symbol").GetString() != "QQQ" ||
                    root.TryGetProperty("currency", out var currency) && currency.GetString() != "USD")
                    throw new InvalidDataException();
                foreach (var bar in Property(root, "bars").EnumerateArray())
                {
                    if (Property(bar, "t").GetString() is not { } text || !TryBarStart(text, out var at) ||
                        at != hours.Open.AddMinutes(rows.Count) || at >= through)
                        throw new InvalidDataException();
                    rows.Add(new(at, Price(Property(bar, "o")), Price(Property(bar, "h")),
                        Price(Property(bar, "l")), Price(Property(bar, "c"))));
                }
                var token = Property(root, "next_page_token").GetString();
                if (token == null) break;
                if (token.Length is 0 or > 2048 || rows.Count >= expected || tokens.Count >= 8 || !tokens.Add(token))
                    throw new InvalidDataException();
                next = url + "&page_token=" + Uri.EscapeDataString(token);
            }
            if (rows.Count != expected) throw new PortfolioError(409, "Alpaca QQQ minutes incomplete");
            var bars = rows.ToArray();
            hours.Verify(bars, through);
            return bars;
        }
    }
}
