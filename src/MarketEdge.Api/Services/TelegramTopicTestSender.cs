using System.Net.Http.Json;
using System.Text.Json;
using OpenTelemetry;

namespace MarketEdge.Api.Services;

public interface ITelegramTopicTestSender
{
    Task TestAsync(string botToken, long chat, int thread, CancellationToken ct);
    Task SendWatchlistAsync(string botToken, long chat, int thread, string text, CancellationToken ct);
    Task SendPrivateAsync(string botToken, long chat, string text, CancellationToken ct);
}

public sealed class TelegramTopicTestSender : ITelegramTopicTestSender
{
    // Bot API tokens are part of the URL. No logging handlers, redirects, proxy or trace propagation.
    private static readonly HttpClient Client = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 32_768 };

    public Task TestAsync(string botToken, long chat, int thread, CancellationToken ct) =>
        SendWatchlistAsync(botToken, chat, thread,
            "MarketEdge topic test. If this is the intended topic, return to portfolio Settings and save it. No watchlist was run.", ct);

    public async Task SendWatchlistAsync(string botToken, long chat, int thread, string text, CancellationToken ct)
    {
        using var suppressed = SuppressInstrumentationScope.Begin();
        try
        {
            using var response = await Client.PostAsJsonAsync($"https://api.telegram.org/bot{botToken}/sendMessage",
                new { chat_id = chat, message_thread_id = thread, disable_notification = true, text }, ct);
            if (!response.IsSuccessStatusCode)
                throw new PortfolioError(422, "Telegram did not confirm delivery. Check the topic and the bot's posting permission.");
            using var reply = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (!CorrectDestination(reply.RootElement, chat, thread))
                throw new PortfolioError(422, "Telegram did not confirm the requested forum topic.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            throw new PortfolioError(502, "Delivery could not be confirmed. Check the topic before sending again.");
        }
    }

    public async Task SendPrivateAsync(string botToken, long chat, string text, CancellationToken ct)
    {
        using var suppressed = SuppressInstrumentationScope.Begin();
        try
        {
            using var response = await Client.PostAsJsonAsync($"https://api.telegram.org/bot{botToken}/sendMessage",
                new { chat_id = chat, text }, ct);
            if (!response.IsSuccessStatusCode)
                throw new PortfolioError(422, "Telegram did not confirm delivery to the private chat.");
            using var reply = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (!CorrectPrivateDestination(reply.RootElement, chat))
                throw new PortfolioError(422, "Telegram did not confirm the owner's private chat.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            throw new PortfolioError(502, "Delivery could not be confirmed. Check the private chat before asking again.");
        }
    }

    internal static bool CorrectPrivateDestination(JsonElement root, long chat) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
        && root.TryGetProperty("result", out var m) && m.ValueKind == JsonValueKind.Object
        && m.TryGetProperty("chat", out var c) && c.ValueKind == JsonValueKind.Object
        && c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var cid) && cid == chat
        && c.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "private";

    internal static bool CorrectDestination(JsonElement root, long chat, int thread) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
        && root.TryGetProperty("result", out var m) && m.ValueKind == JsonValueKind.Object
        && m.TryGetProperty("is_topic_message", out var topic) && topic.ValueKind == JsonValueKind.True
        && m.TryGetProperty("message_thread_id", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var tid) && tid == thread
        && m.TryGetProperty("chat", out var c) && c.ValueKind == JsonValueKind.Object
        && c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var cid) && cid == chat
        && c.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "supergroup"
        && c.TryGetProperty("is_forum", out var forum) && forum.ValueKind == JsonValueKind.True;
}
