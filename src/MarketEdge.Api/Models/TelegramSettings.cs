using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

public sealed class TelegramOwnerBot
{
    public Guid TenantId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid IntegrationId { get; set; }
    public long BotUserId { get; set; }
    public int BotVersion { get; set; }
    [JsonIgnore] public required byte[] Ciphertext { get; set; }
    public long? LinkedSenderId { get; set; }
    public long? GroupId { get; set; }
    public Guid? ListenerId { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public long NextOffset { get; set; }
    public DateTimeOffset? OffsetAdvancedAt { get; set; }
}

public sealed class TelegramPortfolioTopic
{
    public Guid PortfolioId { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerId { get; set; }
    public int RouteVersion { get; set; }
    public long? ChatId { get; set; }
    public int? MessageThreadId { get; set; }
    public bool Enabled { get; set; }
    public bool NotifyPlans { get; set; }
    public bool NotifyTrades { get; set; }
}

internal sealed record TelegramLinkChallenge(string Digest, Guid TenantId, Guid OwnerId, Guid PortfolioId, string Kind,
    int BotVersion, int RouteVersion, DateTimeOffset ExpiresAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramSettingsWrite(int BotVersion, int RouteVersion, bool Enabled, bool NotifyPlans, bool NotifyTrades,
    [property: JsonPropertyName("token")] string? BotToken = null)
{
    public override string ToString() => nameof(TelegramSettingsWrite);
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramChallengeRequest(string Kind, int BotVersion, int RouteVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramOutboundTopic(string ChatId, int MessageThreadId, int BotVersion, int RouteVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramTopicVersions(int BotVersion, int RouteVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramWatchlistRunSummary(int? ScreenedCount, IReadOnlyList<string> ShortlistedTickers,
    IReadOnlyList<string> SelectedTickers);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramWatchlistRequest(Guid RequestId, Guid? ProposalId = null, Guid? PlanId = null,
    string? RunStatus = null, TelegramWatchlistRunSummary? RunSummary = null);
public sealed record TelegramWatchlistSent(Guid PortfolioId, Guid RequestId, string Market, DateOnly Session, int Count, string Source);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramOutboundSave(TelegramOutboundTopic Destination, string Receipt)
{
    public override string ToString() => nameof(TelegramOutboundSave);
}
public sealed record TelegramTopicTestResult(string Receipt, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(TelegramTopicTestResult);
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramSessionRequest(Guid ListenerId);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramHeartbeatRequest(Guid ListenerId, int BotVersion, long? NextOffset = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TelegramVerifyRequest(Guid ListenerId, int BotVersion, string Code, string SenderId, string ChatId,
    int? MessageThreadId, string ChatType, bool IsForum)
{
    public override string ToString() => nameof(TelegramVerifyRequest);
}
public sealed record TelegramSettingsView(Guid PortfolioId, bool BotConfigured, string? BotUserId, bool Linked,
    string? SenderId, string? ChatId, int? MessageThreadId, int BotVersion, int RouteVersion, bool Enabled,
    bool NotifyPlans, bool NotifyTrades, DateTimeOffset? HeartbeatAt);
public sealed record TelegramAgentSettings(Guid PortfolioId, string Market, string AgentAlias, bool Enabled, int Revision,
    long? ChatId, int? TopicId);
public sealed record TelegramTransportRoute(Guid PortfolioId, string Market, bool Enabled, int BotVersion, int RouteVersion,
    string? ChatId, int? MessageThreadId);
public sealed record TelegramTransportState(string BotUserId, int BotVersion, string? LinkedSenderId, long NextOffset,
    TelegramTransportRoute[] Routes)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; init; }
    public override string ToString() => nameof(TelegramTransportState);
}
