using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services;

public sealed class KiteCandleException : Exception
{
    public const string ReloginRequired = "relogin-required";
    public const string QuotePermissionDenied = "quote-permission-denied";
    public const string ProviderUnavailable = "provider-unavailable";

    internal KiteCandleException(string code) : base(code) => Code = code;
    public string Code { get; }
}

internal static class KiteSwingCandleRegistration
{
    internal static void AddKiteSwingCandleClient(this IServiceCollection services) =>
        services.AddHttpClient<IKiteSwingCandleClient, KiteSwingCandleClient>(client => client.Timeout = TimeSpan.FromSeconds(8))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(3)
            })
            .RemoveAllLoggers();
}

public sealed class KiteSwingCandleClient(HttpClient http) : IKiteSwingCandleClient
{
    private static readonly TimeSpan Bar = TimeSpan.FromMinutes(5);

    // The caller supplies owner-bound credentials, an NSE trading symbol and a nonfuture end.
    public async Task<decimal?> ReadCloseAsync(string apiKey, string accessToken, string symbol,
        DateTimeOffset candleEnd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (symbol is not { Length: > 0 and <= 50 } || !char.IsAsciiLetterOrDigit(symbol[0]) ||
            symbol.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '&' or '.')))
            throw new ArgumentException("Expected a bare NSE trading symbol.", nameof(symbol));
        if (!CredentialPart(apiKey) || !CredentialPart(accessToken))
            throw Unavailable(); // Never invalidate an owner's session without a rejection from Kite.
        if (candleEnd.UtcTicks % Bar.Ticks != 0 || candleEnd.UtcTicks < Bar.Ticks ||
            candleEnd.UtcTicks > DateTimeOffset.MaxValue.Ticks - Ist.Ticks)
            return null;

        var key = "NSE:" + symbol.ToUpperInvariant();
        var auth = new AuthenticationHeaderValue("token", $"{apiKey}:{accessToken}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15)); // Covers both requests, including their bodies.
        try
        {
            var quotes = await GetDataAsync(http, $"{Origin}/quote/ohlc?i={Uri.EscapeDataString(key)}", auth, deadline.Token);
            var quote = Property(quotes, key); // Kite omits the requested key when no quote exists.
            if (quote.ValueKind == JsonValueKind.Undefined) return null;
            var token = Property(quote, "instrument_token");
            if (token.ValueKind != JsonValueKind.Number || !token.TryGetUInt32(out var id) || id == 0)
                throw Unavailable();

            var end = candleEnd.ToOffset(Ist);
            var start = end - Bar;
            // Kite's second-resolution "to" is inclusive. Do not request the next, possibly live bar.
            var url = FormattableString.Invariant(
                $"{Origin}/instruments/historical/{id}/5minute?from={QueryTime(start)}&to={QueryTime(end.AddSeconds(-1))}");
            var history = await GetDataAsync(http, url, auth, deadline.Token);
            return ReadBar(Property(history, "candles"), start);
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw Unavailable();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            throw Unavailable();
        }
    }

}

internal static class KiteRead
{
    internal const string Origin = "https://api.kite.trade";
    internal static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    internal static bool CredentialPart(string? s) => s is { Length: > 0 and <= 512 } &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+' or '/' or '=');

    internal static string QueryTime(DateTimeOffset t) =>
        Uri.EscapeDataString(t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

    internal static async Task<JsonElement> GetDataAsync(HttpClient http, string url, AuthenticationHeaderValue auth,
        CancellationToken ct, int maxBytes = 32 * 1024, JsonValueKind expected = JsonValueKind.Object)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = auth;
        request.Headers.Add("X-Kite-Version", "3");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadDataAsync(response, maxBytes, ct, expected);
    }

    internal static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct,
        JsonValueKind expected = JsonValueKind.Object)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new KiteCandleException(KiteCandleException.ReloginRequired);
        var fallback = response.StatusCode == HttpStatusCode.Forbidden
            ? KiteCandleException.QuotePermissionDenied : KiteCandleException.ProviderUnavailable;
        try
        {
            if (response.Content.Headers.ContentLength > maxBytes) throw new KiteCandleException(fallback);
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[maxBytes + 1];
            var n = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
            if (n > maxBytes) throw new KiteCandleException(fallback);
            using var json = JsonDocument.Parse(bytes.AsMemory(0, n));
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error_type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.ValueEquals("TokenException"))
                throw new KiteCandleException(KiteCandleException.ReloginRequired);
            if (!response.IsSuccessStatusCode) throw new KiteCandleException(fallback);
            var status = Property(root, "status");
            var data = Property(root, "data");
            if (status.ValueKind != JsonValueKind.String || !status.ValueEquals("success") ||
                data.ValueKind != expected)
                throw Unavailable();
            return data.Clone();
        }
        catch (JsonException)
        {
            throw new KiteCandleException(fallback);
        }
    }

    // Do not silently use the last of two conflicting bindings.
    internal static JsonElement Property(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw Unavailable();
        JsonElement value = default;
        foreach (var p in obj.EnumerateObject())
        {
            if (!p.NameEquals(name)) continue;
            if (value.ValueKind != JsonValueKind.Undefined) throw Unavailable();
            value = p.Value;
        }
        return value;
    }

    internal static decimal? ReadBar(JsonElement rows, DateTimeOffset start)
    {
        if (rows.ValueKind != JsonValueKind.Array) throw Unavailable();
        decimal? close = null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is not (6 or 7) ||
                row[0].ValueKind != JsonValueKind.String || !TryBarStart(row[0].GetString()!, out var time))
                throw Unavailable();
            if (time != start) continue;
            var open = Price(row[1]);
            var high = Price(row[2]);
            var low = Price(row[3]);
            var last = Price(row[4]);
            if (close.HasValue || low > open || low > last || high < open || high < last)
                throw Unavailable();
            close = last;
        }
        return close;
    }

    internal static bool TryBarStart(string text, out DateTimeOffset time)
    {
        // Kite documents +0530; also accept colon offsets and UTC, never an offsetless local time.
        if (text.EndsWith('Z')) text = text[..^1] + "+00:00";
        else if (text.Length >= 5 && text[^5] is '+' or '-') text = text.Insert(text.Length - 2, ":");
        return DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    internal static decimal Price(JsonElement number)
    {
        if (number.ValueKind != JsonValueKind.Number || !number.TryGetDecimal(out var p) || p is <= 0 or > 1_000_000_000m)
            throw Unavailable();

        // TryGetDecimal may round, even bringing an out-of-bounds price just inside the cap.
        // At the returned scale only trailing zeroes may have been discarded from the wire value.
        var digits = number.GetRawText().AsSpan();
        var e = digits.IndexOfAny('e', 'E');
        int exponent = 0;
        if (e >= 0)
        {
            if (!int.TryParse(digits[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                throw Unavailable();
            digits = digits[..e];
        }
        var dot = digits.IndexOf('.');
        var fractional = dot < 0 ? 0 : digits.Length - dot - 1;
        long discarded = (long)fractional - exponent - p.Scale;
        for (var i = digits.Length - 1; discarded > 0 && i >= 0; i--)
        {
            if (digits[i] == '.') continue;
            if (digits[i] != '0') throw Unavailable();
            discarded--;
        }
        return p;
    }

    internal static KiteCandleException Unavailable() => new(KiteCandleException.ProviderUnavailable);
}
