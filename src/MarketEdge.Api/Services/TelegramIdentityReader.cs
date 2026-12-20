using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTelemetry;

namespace MarketEdge.Api.Services;

public sealed record TelegramIdentity(int BotVersion, string BotId, string? Name, string? Username,
    IReadOnlyDictionary<string, string> GroupTitles);

public sealed class TelegramIdentityReader(HttpClient client)
{
    private sealed record Reply(bool Ok, Entity? Result);
    private sealed record Entity(long Id, string? Username, string? Type, string? Title,
        [property: JsonPropertyName("is_bot")] bool IsBot,
        [property: JsonPropertyName("first_name")] string? FirstName,
        [property: JsonPropertyName("last_name")] string? LastName,
        [property: JsonPropertyName("is_forum")] bool IsForum);

    public async Task<TelegramIdentity> ReadAsync(string token, int version, IEnumerable<long> chatIds, CancellationToken ct)
    {
        var separator = token.IndexOf(':');
        if (separator <= 0 || !long.TryParse(token.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture,
                out var botId) || botId <= 0)
            throw new PortfolioError(503, "The saved Telegram bot is unavailable.");

        var groups = new Dictionary<string, string>();
        var id = botId.ToString(CultureInfo.InvariantCulture);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));

        // Only project verified display fields. A Telegram error can contain a credential-bearing URL.
        async Task<Entity?> Lookup(string method, object payload)
        {
            using var suppressed = SuppressInstrumentationScope.Begin();
            try
            {
                using var response = await client.PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}",
                    payload, deadline.Token);
                if (!response.IsSuccessStatusCode) return null;
                var reply = await response.Content.ReadFromJsonAsync<Reply>(deadline.Token);
                return reply is { Ok: true } ? reply.Result : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        bool Displayable(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            && !value.Contains(token, StringComparison.Ordinal);

        var me = await Lookup("getMe", new { });
        if (me is not { IsBot: true } || me.Id != botId || !Displayable(me.FirstName) ||
            !Displayable(me.Username) || !me.Username!.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return new(version, id, null, null, groups);

        foreach (var chat in chatIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) break;
            var group = await Lookup("getChat", new { chat_id = chat });
            if (group is { Type: "supergroup", IsForum: true } && group.Id == chat && Displayable(group.Title))
                groups.Add(chat.ToString(CultureInfo.InvariantCulture), group.Title!);
        }
        var name = Displayable(me.LastName) ? $"{me.FirstName} {me.LastName}" : me.FirstName;
        return new(version, id, name, me.Username, groups);
    }
}
