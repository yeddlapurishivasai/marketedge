using System.ComponentModel.DataAnnotations;

namespace MarketEdge.Api.Models;

public sealed class BrokerAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid OwnerId { get; set; }
    [MaxLength(10)] public string Market { get; set; } = "india";
    [MaxLength(20)] public required string Broker { get; set; }
    [MaxLength(80)] public required string Label { get; set; }
    [MaxLength(100)] public string? BrokerUserId { get; set; }
    public bool UsesTotp { get; set; }
    public string? ProtectedCredentials { get; set; }
    public string? ProtectedToken { get; set; }
    public DateTimeOffset? LoginAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    [MaxLength(24)] public string Status { get; set; } = "disconnected";
    public bool IsDataDefault { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
}
