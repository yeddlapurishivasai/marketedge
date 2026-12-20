using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketEdge.Api.Models;
using Microsoft.Extensions.Options;

namespace MarketEdge.Api.Services;

public record FoundryResponse(string OutputText, AiInferenceUsage Usage);

public interface IAzureAiFoundryClient
{
    Task<FoundryResponse> CreateTransientResponseAsync(
        string instructions, string input, int maxOutputTokens, JsonElement format, CancellationToken cancellationToken);

    Task<FoundryResponse> CreateResponseAsync(
        string instructions,
        string input,
        bool enableWebSearch,
        int maxOutputTokens,
        CancellationToken cancellationToken = default);
}

public class AzureAiFoundryClient : IAzureAiFoundryClient
{
    private readonly HttpClient _httpClient;
    private readonly AzureAiFoundryOptions _options;
    private string? _portfolioModel;

    public AzureAiFoundryClient(HttpClient httpClient, IOptions<AzureAiFoundryOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    private string? expectedModel;

    internal static AzureAiFoundryClient ForPortfolio(HttpClient http, string endpoint, string deployment, string key,
        string? baseModel = null)
    {
        if (!PortfolioFoundryEndpoint.IsValid(endpoint) || deployment is not { Length: > 0 and <= 120 }
            || !deployment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || key is not { Length: > 0 and <= 1024 } || key.Any(c => c is < '!' or > '~'))
            throw new PortfolioError(409, "A valid Azure Foundry endpoint, deployment and API key are required.");
        if (!PortfolioFoundryEndpoint.SupportedModel(baseModel ?? deployment))
            throw new PortfolioError(409, "Configure a supported Responses model for this deployment.");
        return new(http, Options.Create(new AzureAiFoundryOptions { Endpoint = endpoint, Model = deployment, ApiKey = key }))
            { expectedModel = baseModel ?? deployment };
    }

    internal JsonObject PortfolioEnvelope(int maxOutputTokens, JsonElement format)
    {
        var body = RequestBody("", "", false, maxOutputTokens, format);
        if (expectedModel?.StartsWith("gpt-4", StringComparison.Ordinal) == true) body.Remove("reasoning");
        body["truncation"] = "disabled";
        return body;
    }

    internal async Task<FoundryResponse> CreatePortfolioResponseAsync(JsonObject body, CancellationToken ct)
    {
        try
        {
            return await SendAsync(body, transient: true, portfolio: true, ct);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new PortfolioError(409, "Foundry returned an invalid review response. No paid retry.");
        }
    }

    public Task<FoundryResponse> CreateResponseAsync(
        string instructions,
        string input,
        bool enableWebSearch,
        int maxOutputTokens,
        CancellationToken cancellationToken = default) =>
        SendAsync(instructions, input, enableWebSearch, maxOutputTokens, null, cancellationToken);

    public Task<FoundryResponse> CreateTransientResponseAsync(
        string instructions, string input, int maxOutputTokens, JsonElement format, CancellationToken cancellationToken) =>
        SendAsync(instructions, input, false, maxOutputTokens, format, cancellationToken);

    private async Task<FoundryResponse> SendAsync(string instructions, string input, bool enableWebSearch,
        int maxOutputTokens, JsonElement? format, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Endpoint)
            || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.Model))
            throw new InvalidOperationException("Azure AI Foundry endpoint, API key, and model must be configured.");

        return await SendAsync(RequestBody(instructions, input, enableWebSearch, maxOutputTokens, format),
            format.HasValue, portfolio: false, cancellationToken);
    }

    private JsonObject RequestBody(string instructions, string input, bool enableWebSearch,
        int maxOutputTokens, JsonElement? format)
    {
        var body = new JsonObject
        {
            ["model"] = _options.Model,
            ["instructions"] = instructions,
            ["input"] = input,
            ["max_output_tokens"] = maxOutputTokens,
            ["reasoning"] = new JsonObject { ["effort"] = _options.ReasoningEffort }
        };
        if (format.HasValue)
        {
            body["store"] = false;
            body["text"] = new JsonObject { ["format"] = JsonObject.Create(format.Value) };
        }
        if (enableWebSearch)
            body["tools"] = new JsonArray(new JsonObject { ["type"] = "web_search_preview" });
        return body;
    }

    private async Task<FoundryResponse> SendAsync(JsonObject body, bool transient, bool portfolio,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("api-key", _options.ApiKey);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && transient)
            throw new HttpRequestException("Foundry analysis failed.", null, response.StatusCode);
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Azure AI Foundry returned {(int)response.StatusCode}: {SanitizeError(responseText)}");

        using var document = JsonDocument.Parse(responseText);
        var root = document.RootElement;
        var status = root.TryGetProperty("status", out var statusElement)
            ? statusElement.GetString()
            : null;
        if (portfolio && (status != "completed" || !root.TryGetProperty("model", out var model)
            || !MatchesDeployment(model.GetString())
            || root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
            || root.TryGetProperty("incomplete_details", out var incomplete) && incomplete.ValueKind != JsonValueKind.Null))
            throw new PortfolioError(409, "Foundry returned an incomplete response or an unexpected model. No paid retry.");
        var output = ExtractOutputText(root, transient, portfolio);
        if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException(
                $"Azure AI Foundry response did not complete with text output (status: {status ?? "unknown"}).");

        var usage = root.GetProperty("usage");
        var inputTokens = usage.GetProperty("input_tokens").GetInt64();
        var outputTokens = usage.GetProperty("output_tokens").GetInt64();
        var cachedTokens = usage.TryGetProperty("input_tokens_details", out var details)
            && details.TryGetProperty("cached_tokens", out var cached)
                ? cached.GetInt64()
                : 0;
        return new FoundryResponse(output, new AiInferenceUsage(inputTokens, outputTokens, cachedTokens));
    }

    private bool MatchesDeployment(string? model)
    {
        if (_portfolioModel is not null) return model == _portfolioModel;
        var deployment = expectedModel ?? _options.Model;
        if (model is null || model != deployment && !(model.StartsWith(deployment + "-", StringComparison.Ordinal)
            && DateOnly.TryParseExact(model.AsSpan(deployment.Length + 1), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)))
            return false;
        _portfolioModel = model;
        return true;
    }

    private static string ExtractOutputText(JsonElement root, bool transient, bool portfolio)
    {
        if (!root.TryGetProperty("output", out var outputItems)) return string.Empty;
        string? selected = null;
        foreach (var outputItem in outputItems.EnumerateArray())
        {
            if (transient && outputItem.TryGetProperty("type", out var kind))
            {
                if (kind.ValueEquals("reasoning")) continue;
                if (!kind.ValueEquals("message")) throw new JsonException("Unexpected analysis output type.");
            }
            if (portfolio && (!outputItem.GetProperty("type").ValueEquals("message")
                || !outputItem.GetProperty("role").ValueEquals("assistant")
                || !outputItem.GetProperty("status").ValueEquals("completed")
                || outputItem.GetProperty("content").GetArrayLength() != 1))
                throw new JsonException("Expected one completed assistant response.");
            if (!outputItem.TryGetProperty("content", out var contentItems)) continue;
            foreach (var contentItem in contentItems.EnumerateArray())
            {
                if (contentItem.TryGetProperty("type", out var type)
                    && type.GetString() == "output_text"
                    && contentItem.TryGetProperty("text", out var text))
                {
                    if (!transient) return text.GetString() ?? string.Empty;
                    if (selected != null) throw new JsonException("Multiple selection objects.");
                    selected = text.GetString() ?? string.Empty;
                }
                else if (transient) throw new JsonException("Unexpected analysis content.");
            }
        }
        return selected ?? string.Empty;
    }

    private static string SanitizeError(string responseText) =>
        responseText.Length <= 1000 ? responseText : responseText[..1000];
}