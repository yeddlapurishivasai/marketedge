using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

public sealed record TelegramTextEntity(string Type, int Offset, int Length);
public sealed record TelegramFormattedMessage(string Text, IReadOnlyList<TelegramTextEntity> Entities);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramWatchlistRunSummary(int? ScreenedCount, IReadOnlyList<string> ShortlistedTickers,
    IReadOnlyList<string> SelectedTickers);

public sealed record TelegramTopicTestResult(string Receipt, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(TelegramTopicTestResult);
}
