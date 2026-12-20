using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Models;

public sealed class PortfolioModel
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Provider { get; set; } = "azure_foundry";
    public string Name { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string Deployment { get; set; } = "";
    public string? BaseModel { get; set; }
    public string ProtectedKey { get; set; } = "";
    [Precision(18, 6)] public decimal InputRate { get; set; }
    [Precision(18, 6)] public decimal OutputRate { get; set; }
    public int ContextTokens { get; set; }
    public int OutputTokens { get; set; }
    public bool Enabled { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed class PortfolioBot
{
    [Key] public Guid TenantId { get; set; }
    public string ProtectedToken { get; set; } = "";
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed class PortfolioDestination
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
    public long ChatId { get; set; }
    public int ThreadId { get; set; }
    public int BotVersion { get; set; }
    public bool Enabled { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed class PortfolioAutomation
{
    [Key] public Guid PortfolioId { get; set; }
    public Guid TenantId { get; set; }
    public Guid? ModelId { get; set; }
    public Guid? AccountId { get; set; }
    public int BudgetMicroUsd { get; set; } = 150_000;
    public bool AutoStart { get; set; } = true;
    public bool NightlyEnabled { get; set; } = true;
    public TimeOnly NightlyTime { get; set; }
    public DateOnly? Session { get; set; }
    // A matching session without a start is an explicit Stop today.
    public DateTimeOffset? StartedAt { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed record PortfolioSubscription(Guid TenantId, Guid PortfolioId, Guid DestinationId, Guid BindingId);

public sealed class PortfolioWorkerJob
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public DateOnly Session { get; set; }
    public int Attempt { get; set; }
    public required string Kind { get; set; }
    public DateTimeOffset? CandleEnd { get; set; }
    public string Status { get; set; } = "queued";
    public int Version { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset At { get; set; }
    public string? Detail { get; set; }
    public Guid? ModelId { get; set; }
    public int? ModelVersion { get; set; }
    public int? BudgetMicroUsd { get; set; }
    [Precision(18, 6)] public decimal? InputRate { get; set; }
    [Precision(18, 6)] public decimal? OutputRate { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}

public sealed class PortfolioHeartbeat
{
    public int Id { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class PortfolioNotificationPart
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public Guid EventId { get; set; }
    public Guid DestinationId { get; set; }
    public Guid BindingId { get; set; }
    public int Part { get; set; }
    public long ChatId { get; set; }
    public int ThreadId { get; set; }
    public int BotVersion { get; set; }
    public int DestinationVersion { get; set; }
    public required string Message { get; set; }
    public string Status { get; set; } = "pending";
    public DateTimeOffset At { get; set; }
}
