using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Models;

[Table("ScalpSettings", Schema = "portfolio")]
internal sealed class ScalpConfiguration
{
    [Key] public Guid PortfolioId { get; set; }
    public int Lots { get; set; }
    public int ModelVersion { get; set; }
    public DateTimeOffset? Heartbeat { get; set; }
    public string? Problem { get; set; }
    public DateTimeOffset? StopRequestedAt { get; set; }
}

[Table("ScalpRuns", Schema = "portfolio")]
internal sealed class ScalpRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)] public long Sequence { get; set; }
    public Guid PortfolioId { get; set; }
    public DateOnly Session { get; set; }
    public bool Simulation { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Status { get; set; } = "queued";
    public bool Active { get; set; } = true;
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public Guid ModelId { get; set; }
    public int ModelVersion { get; set; }
    public required string ModelName { get; set; }
    public required string Deployment { get; set; }
    [Precision(18, 6)] public decimal InputRate { get; set; }
    [Precision(18, 6)] public decimal OutputRate { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? AccountVersion { get; set; }
    public int Lots { get; set; }
    public int SettingsVersion { get; set; }
    public int Budget { get; set; }
    public int DailyBudget { get; set; }
    public int Spent { get; set; }
    public string Source { get; set; } = "";
    public string? Error { get; set; }
    public string Bindings { get; set; } = "[]";
    public string State { get; set; } = "{}";
    public bool OpenTrade { get; set; }
    public int Unsettled { get; set; }
    [Precision(19, 6)] public decimal Points { get; set; }
    [Precision(28, 6)] public decimal? Realized { get; set; }
    public DateTimeOffset? LastObservation { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

[Table("ScalpReviews", Schema = "portfolio"), PrimaryKey(nameof(RunId), nameof(SignalAt))]
internal sealed class ScalpReview
{
    public Guid RunId { get; set; }
    public DateTimeOffset SignalAt { get; set; }
    public Guid PortfolioId { get; set; }
    public required string Digest { get; set; }
    public Guid ModelId { get; set; }
    public int ModelVersion { get; set; }
    public int Reserved { get; set; }
    public int Charged { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public int ElapsedMs { get; set; }
    public string? Answer { get; set; }
    public string? Failure { get; set; }
}

[Table("ScalpTape", Schema = "portfolio"), PrimaryKey(nameof(RunId), nameof(Sequence))]
internal sealed record ScalpTape(Guid RunId, int Sequence, byte[] Payload);

[Table("ScalpRequests", Schema = "portfolio"), PrimaryKey(nameof(PortfolioId), nameof(RequestId))]
internal sealed record ScalpRequest(Guid PortfolioId, Guid RequestId, string Digest, Guid RunId);

[Table("ScalpMessages", Schema = "portfolio")]
internal sealed record ScalpMessage([property: Key] Guid EventId, Guid RunId, int Sequence, bool Simulation);
