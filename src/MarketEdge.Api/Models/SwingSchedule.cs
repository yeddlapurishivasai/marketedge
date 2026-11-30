using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

public sealed class SwingSchedule
{
    public Guid PortfolioId { get; set; }
    public bool Enabled { get; set; }
    public int PostCloseDelayMinutes { get; set; }
    public int Version { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

public sealed class SwingScheduleJob
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public DateOnly Session { get; set; }
    public required string Slot { get; set; }
    public int Version { get; set; }
    public Guid PrincipalId { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public required string Status { get; set; }
    public string? ErrorCode { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetSwingSchedule([property: JsonRequired] bool Enabled, [property: JsonRequired] int PostCloseDelayMinutes,
    [property: JsonRequired] int Version);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClaimSwingSchedule([property: JsonRequired] string Market);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FinishSwingSchedule(Guid JobId, string Status, string? ErrorCode);
public sealed record SwingOpportunity(DateOnly Session, string Slot, DateTimeOffset DueAt, DateTimeOffset ExpiresAt);
public sealed record SwingJobStatus(DateOnly Session, string Slot, DateTimeOffset DueAt, DateTimeOffset ExpiresAt,
    string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? ErrorCode);
public sealed record SwingScheduleView(bool Enabled, int PostCloseDelayMinutes, int Version,
    string Status, SwingJobStatus? Last, SwingOpportunity? Next, IReadOnlyList<string> Blockers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SwingJobStatus>? Recent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WatchlistClockIst = null);
public sealed record SwingClaim(Guid JobId, Guid PortfolioId, string Market, SwingOpportunity Window);
public sealed record SwingClaimResponse(SwingClaim? Job);
