using System.Text.RegularExpressions;

namespace MarketEdge.Api.Services;

public static partial class PortfolioFoundryEndpoint
{
    // Match the original URL, not a URI normalized past user-info, escapes or dot segments.
    [GeneratedRegex(@"\A(?i:https://[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.(?:openai|services\.ai|cognitiveservices)\.azure\.com)/openai/v1/responses\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Responses();

    public static bool IsValid(string? endpoint) =>
        endpoint is { Length: > 0 and <= 512 } && endpoint.All(char.IsAscii) && Responses().IsMatch(endpoint);

    public static bool IsAstra(string model) =>
        model == "gpt-6.3-astra" || model.StartsWith("gpt-6.3-astra-", StringComparison.Ordinal)
            && DateOnly.TryParseExact(model.AsSpan("gpt-6.3-astra-".Length), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);

    public static bool SupportedModel(string model)
    {
        string[] profiles = ["gpt-4o", "gpt-4.1", "gpt-5", "gpt-6-sol", "o1", "o3", "o4-mini"];
        return model is { Length: > 0 and <= 120 } && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')
            && (IsAstra(model) || profiles.Any(p => model == p || model.StartsWith(p + "-", StringComparison.Ordinal)
                || p == "gpt-5" && model.StartsWith("gpt-5.", StringComparison.Ordinal)));
    }
}
