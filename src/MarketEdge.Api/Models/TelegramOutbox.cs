namespace MarketEdge.Api.Models;

public sealed class TelegramDelivery
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public Guid IntegrationId { get; set; }
    public Guid ReceiptId { get; set; }
    public required string Kind { get; set; }
    public int BotVersion { get; set; }
    public int BindingVersion { get; set; }
    public long ChatId { get; set; }
    public int ThreadId { get; set; }
    public required string Message { get; set; }
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}

public sealed record TelegramDeliveryClaim(Guid DeliveryId, Guid LeaseId);
public sealed record TelegramOutboxClaimRequest(Guid ListenerId, int BotVersion);
public sealed record TelegramOutboxBeginRequest(Guid ListenerId, int BotVersion, Guid LeaseId);
public sealed record TelegramOutboxAckRequest(Guid ListenerId, int BotVersion, Guid LeaseId, string? Outcome, int? RetryAfterSeconds = null);
public sealed record TelegramDeliveryBegin(Guid LeaseId);
public sealed record TelegramDeliverySend(long ChatId, int MessageThreadId, string Text, int BotVersion,
    Guid PortfolioId, int RouteVersion, IReadOnlyList<TelegramTextEntity>? Entities = null);
public sealed record TelegramTextEntity(string Type, int Offset, int Length);
public sealed record TelegramFormattedMessage(string Text, IReadOnlyList<TelegramTextEntity> Entities);
public sealed record TelegramDeliveryAck(Guid LeaseId, string? Outcome, int? RetryAfterSeconds = null);
public sealed record TelegramTestRequest(Guid RequestId);
public sealed record TelegramTestReceipt(Guid DeliveryId, string Status);
public sealed record TelegramDeliverySummary(int Pending, int Failed, int Uncertain, DateTimeOffset? LastSuccessAt);
