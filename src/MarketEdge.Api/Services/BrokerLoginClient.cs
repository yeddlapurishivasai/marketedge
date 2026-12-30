using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MarketEdge.Api.Services;

public sealed class BrokerLoginClient(HttpClient http, TimeProvider clock)
{
    private static readonly string[] SahiScopes = ["profile.read", "marketdata.read"];
    private static readonly string[] SahiOrderScopes = [.. SahiScopes, "orders.read", "orders.write", "positions.read", "funds.read"];

    internal async Task<VerifiedLogin> KiteAsync(BrokerKeys keys, string requestToken, CancellationToken ct)
    {
        var checksum = SHA256.HashData(Encoding.UTF8.GetBytes(keys.KeyId + requestToken + keys.Secret));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{KiteRead.Origin}/session/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["api_key"] = keys.KeyId, ["request_token"] = requestToken,
                ["checksum"] = Convert.ToHexString(checksum).ToLowerInvariant()
            })
        };
        request.Headers.Add("X-Kite-Version", "3");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new PortfolioError(400, "Kite login failed. Check the app details and retry.");
        var result = await ReadAsync(response, ct);
        if (Text(result, "status") != "success" || !result.TryGetProperty("data", out var data) ||
            Text(data, "api_key") != keys.KeyId || !KiteRead.CredentialPart(Text(data, "access_token")))
            throw InvalidResponse();
        var ist = clock.GetUtcNow().ToOffset(KiteRead.Ist);
        var expiry = new DateTimeOffset(ist.Date.AddDays(1).AddHours(6), KiteRead.Ist);
        return new(Text(data, "user_id"), Text(data, "access_token"), expiry.ToUniversalTime());
    }

    internal async Task<VerifiedLogin> SahiAsync(BrokerKeys keys, bool usesTotp, string? code, CancellationToken ct,
        bool allowOrders = false)
    {
        keys.ValidateSahi();
        var requested = allowOrders ? SahiOrderScopes : SahiScopes;
        var body = new Dictionary<string, object>
        {
            ["key_id"] = keys.KeyId, ["secret"] = keys.Secret, ["scopes"] = requested
        };
        if (usesTotp)
        {
            if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit))
                throw new PortfolioError(400, "Enter the current six-digit Sahi authenticator code.");
            body["totp"] = code;
        }
        else if (!string.IsNullOrEmpty(code)) throw new PortfolioError(400, "Approve Regular keys on the Sahi dashboard.");
        using var request = SahiRequest(HttpMethod.Post, "https://apis.sahi.com/api/v1/apikeys/token");
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw await SahiLoginErrorAsync(response, keys.KeyId, usesTotp, ct, allowOrders);
        var result = await ReadAsync(response, ct);
        var token = Text(result, "access_token");
        var scopes = Text(result, "scope").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!requested.ToHashSet(StringComparer.Ordinal).SetEquals(scopes))
            throw new PortfolioError(403, allowOrders ? "Sahi did not grant the exact requested trading permissions."
                : "Sahi must grant only profile.read and marketdata.read.");
        var now = clock.GetUtcNow().ToOffset(KiteRead.Ist);
        var boundary = new DateTimeOffset(now.Date.AddHours(6), KiteRead.Ist);
        if (boundary <= now) boundary = boundary.AddDays(1);
        if (!Text(result, "token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_')) ||
            !result.TryGetProperty("expires_at", out var expiry) || expiry.ValueKind != JsonValueKind.String ||
            !expiry.TryGetDateTimeOffset(out var until) || until <= now || until > boundary) throw InvalidResponse();
        using var profile = SahiRequest(HttpMethod.Get, "https://direct.sahi.com/v1/profile");
        profile.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var verified = await http.SendAsync(profile, ct);
        if (!verified.IsSuccessStatusCode)
            throw new PortfolioError(502, "Sahi could not verify the account. Check profile.read access and retry.");
        return new(Text(await ReadAsync(verified, ct), "user_id"), token, until.ToUniversalTime(), allowOrders);
    }

    private static HttpRequestMessage SahiRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("MarketEdge/1.0");
        return request;
    }

    private async Task<PortfolioError> SahiLoginErrorAsync(HttpResponseMessage response, string keyId,
        bool usesTotp, CancellationToken ct, bool allowOrders)
    {
        if ((int)response.StatusCode >= 500) return new(503, "Sahi login is temporarily unavailable.");
        var key = keyId.Length > 7 ? $"API key ending in {keyId[^4..]}" : "API key";
        string? code = null;
        try
        {
            var body = await ReadAsync(response, ct);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var value)
                && value.ValueKind == JsonValueKind.String) code = value.GetString();
        }
        catch (JsonException)
        {
            var kind = response.Content.Headers.ContentLength == 0 ? "empty response" :
                response.Content.Headers.ContentType?.MediaType switch
                {
                    "text/html" => "HTML",
                    "text/plain" => "plain text",
                    "application/json" => "malformed JSON",
                    _ => "unreadable response"
                };
            var at = clock.GetUtcNow().ToOffset(KiteRead.Ist);
            return new(502, $"Sahi login for the {key} returned HTTP {(int)response.StatusCode} ({kind}) at {at:yyyy-MM-dd HH:mm:ss} IST. " +
                "MarketEdge couldn't verify the credentials or approval. If the key matches, report this time and status to developers@sahi.com. Do not send credentials.");
        }

        // Never forward broker-provided error text, which can contain submitted values.
        return (response.StatusCode, code) switch
        {
            (HttpStatusCode.Forbidden, "Forbidden") when usesTotp =>
                new(403, "Sahi denied API access (403). Ask Sahi support to check whether API keys are enabled for your account."),
            (HttpStatusCode.Forbidden, "Forbidden") =>
                new(403, $"Sahi denied login (403). Check that the Regular {key} is approved for the current trading day (resets at 06:00 IST). If approved, ask Sahi support to verify API access on your account."),
            (HttpStatusCode.Forbidden, _) =>
                new(403, "The Sahi login endpoint returned an unrecognized 403 response. Key approval could not be checked."),
            (HttpStatusCode.BadRequest, "InvalidRequest") when allowOrders =>
                new(400, "Verify the key type and Sahi trading scopes: " + string.Join(", ", SahiOrderScopes) + "."),
            (HttpStatusCode.BadRequest, "InvalidRequest") =>
                new(400, "Sahi rejected the login request. Check the key type and that the key includes profile.read and marketdata.read."),
            (HttpStatusCode.Unauthorized, "InvalidTotp") => new(400, "Sahi rejected the authenticator code. Check your clock and enter a fresh code."),
            (HttpStatusCode.Unauthorized, "Locked") => new(403, "Sahi reports this account is locked. Contact Sahi support."),
            (HttpStatusCode.Unauthorized, "Unauthorized") => new(400, "Check the Sahi API key and matching API secret, and confirm the key has not been revoked."),
            (HttpStatusCode.TooManyRequests, "MintLimitReached") => new(429, "Sahi's daily login limit was reached. Retry after 06:00 IST."),
            (HttpStatusCode.TooManyRequests, _) => new(429, "Too many Sahi login attempts. Wait at least 60 seconds before retrying."),
            _ => new(502, $"Sahi login failed with HTTP {(int)response.StatusCode}. Retry later or contact Sahi support.")
        };
    }

    private static PortfolioError InvalidResponse() => new(502, "Broker returned an invalid login response.");
    private static string Text(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw InvalidResponse();

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return json.RootElement.Clone();
    }
}
