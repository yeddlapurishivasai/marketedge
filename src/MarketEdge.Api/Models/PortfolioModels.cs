using System.ComponentModel.DataAnnotations.Schema;

namespace MarketEdge.Api.Models;

public sealed class PaperPortfolio
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerId { get; set; }
    public required string Name { get; set; }
    public required string Market { get; set; }
    public required string Currency { get; set; }
    public string Strategy { get; set; } = "long_swing";
    public bool Archived { get; set; }
    public int Revision { get; set; } = 1;
    public int ProfileVersion { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
}

public sealed record PortfolioProfile(Guid PortfolioId, int Version, string Instructions, string ModelAlias,
    TimeOnly NightlyTime, DateTimeOffset At);
public sealed record PortfolioGrant(Guid PortfolioId, Guid PrincipalId, bool CanPlan, bool CanExecute,
    bool CanReadPositions = false, bool CanOpenPositions = false, bool CanClosePositions = false, bool CanUpdatePositions = false);
public sealed record PortfolioExchangeSession(string Market, DateOnly Date, DateTimeOffset Open,
    DateTimeOffset Close, string Source, DateTimeOffset VerifiedAt);
public sealed record PortfolioCashEntry(Guid Id, Guid PortfolioId, Guid RequestId, string Kind, decimal Amount,
    DateTimeOffset At, string? Note);
public sealed record PortfolioActivity(Guid Id, Guid PortfolioId, Guid ActorId, string Kind, string Detail, DateTimeOffset At);
public sealed record PortfolioTick(Guid PortfolioId, Guid RequestId, DateOnly Session, string Slot, DateTimeOffset At,
    DateTimeOffset? WindowStart, string? ResultJson);
public sealed record SwingRunAction(string Kind, string Reason, string? Ticker = null, Guid? PositionId = null,
    int? Quantity = null, decimal? Price = null, decimal? PreviousStop = null, decimal? Stop = null);
public sealed record SwingRunResult(string Status, Guid RunId, DateOnly Session, DateTimeOffset? WindowStart,
    string Slot, int Revision, IReadOnlyList<SwingRunAction> Actions);
public sealed record PortfolioPlanSelection(Guid PortfolioId, Guid PlanId, string Ticker, int Rank, decimal Confidence,
    string Reason, string StopEvidenceId, decimal Stop, decimal Trigger, decimal MaxEntry, int MaxQuantity);
public sealed record PortfolioFill(Guid Id, Guid PortfolioId, Guid PositionId, Guid RequestId, string Side,
    int Quantity, decimal Price, decimal Fee, string Source, DateTimeOffset ObservedAt, DateTimeOffset At,
    string? RequestHash = null);

public sealed class PortfolioPlan
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public DateOnly TargetSession { get; set; }
    public DateOnly AsOfSession { get; set; }
    public required string SnapshotId { get; set; }
    public required string SourceDigest { get; set; }
    public int ProfileVersion { get; set; }
    public DateTimeOffset At { get; set; }
    public bool Active { get; set; }
}

public sealed class PortfolioWatchItem
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public Guid PlanId { get; set; }
    public required string Ticker { get; set; }
    public int Rank { get; set; }
    public decimal Confidence { get; set; }
    public required string Reason { get; set; }
    public DateOnly FirstSession { get; set; }
    public DateOnly LastSession { get; set; }
    public string Status { get; set; } = "active";
    public decimal Trigger { get; set; }
    public decimal MaxEntry { get; set; }
    public decimal Stop { get; set; }
    public int MaxQuantity { get; set; }
    public required string SetupKey { get; set; }
}

public sealed class PortfolioPosition
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public Guid? WatchItemId { get; set; }
    public required string Ticker { get; set; }
    public int Quantity { get; set; }
    public string Origin { get; set; } = "swing";
    public string InstrumentType { get; set; } = "stock";
    public string Direction { get; set; } = "long";
    public int ContractMultiplier { get; set; } = 1;
    public decimal Entry { get; set; }
    public decimal InitialStop { get; set; }
    public decimal CurrentStop { get; set; }
    public string Status { get; set; } = "open";
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public decimal? LastPrice { get; set; }
    public DateTimeOffset? MarkAt { get; set; }
    public string? Source { get; set; }
    public decimal EntryCost { get; set; }
    public decimal? RealizedPnl { get; set; }

    [NotMapped]
    public decimal? InitialRiskAmount => Origin == "agent" ? Direction == "short" ? null : EntryCost
        : PortfolioStopRisk.Amount(EntryCost, Quantity, InitialStop);
    [NotMapped]
    public decimal? OpenRiskAmount => Status != "open" ? 0m :
        Origin == "agent" ? InitialRiskAmount : PortfolioStopRisk.Amount(EntryCost, Quantity, CurrentStop);
    [NotMapped]
    public decimal? MarketValue => LastPrice is { } mark ? ValueAt(mark) : null;
    [NotMapped]
    public decimal? UnrealizedPnl => Status == "open" ? MarketValue - EntryCost : null;

    internal decimal ValueAt(decimal price)
    {
        var markedNotional = price * Quantity * ContractMultiplier;
        // Return the reserve plus signed P&L. An adverse short may owe more than its reserve.
        return Direction == "short" ? 2 * EntryCost - markedNotional : markedNotional;
    }
}

internal static class PortfolioStopRisk
{
    public static decimal FeePerShare(decimal price) => decimal.Round(price * 0.001m, 6, MidpointRounding.ToPositiveInfinity);

    // EntryCost already includes the paid entry fee. Profits protected by a stop never offset another trade's risk.
    public static decimal Amount(decimal entryCost, int quantity, decimal stop) =>
        Math.Max(0m, entryCost - quantity * (stop - FeePerShare(stop)));
}

public sealed class PortfolioCommand
{
    public Guid Id { get; set; }
    public Guid PortfolioId { get; set; }
    public Guid PositionId { get; set; }
    public Guid RequestId { get; set; }
    public string Status { get; set; } = "pending";
    public DateTimeOffset At { get; set; }
}

public sealed record PortfolioCreateRequest(string? Name, string? Market, decimal Capital,
    string? Instructions, string? ModelAlias, string? Strategy = null);
public sealed record PortfolioSettingsRequest(string? Name, string? Instructions, string? ModelAlias,
    int Revision);
public sealed record PortfolioCapitalRequest(decimal Amount, Guid RequestId, string? Note, int? ExpectedRevision = null,
    bool AdjustInitial = false);
public sealed record PortfolioCloseRequest(Guid RequestId);
public sealed record PortfolioGrantRequest(bool CanPlan, bool CanExecute,
    bool CanReadPositions = false, bool CanOpenPositions = false, bool CanClosePositions = false, bool CanUpdatePositions = false);
public sealed record PortfolioSummary(Guid Id, string Name, string Market, string Currency, string Strategy,
    bool Archived, int Revision, string Instructions, string ModelAlias,
    decimal Cash, decimal ContributedCapital, decimal? Equity, decimal RealizedPnl, DateTimeOffset? LastRunAt,
    decimal InitialCapital, decimal TotalOpenRiskAmount, decimal AgentReservedCapital, bool HasUnboundedOpenRisk);
public sealed record PortfolioObservedPrice(string Ticker, decimal Price, DateTimeOffset ObservedAt, string Source);
public sealed record PortfolioTickRequest(Guid RequestId, int Revision, string Slot,
    IReadOnlyList<PortfolioObservedPrice>? Observations, Guid? CommandId, DateTimeOffset? WindowStart = null);
public sealed record PortfolioSelectionRequest(string? SnapshotId, Guid PortfolioId, DateOnly TargetSession,
    IReadOnlyList<PortfolioPick>? Watchlist);
public sealed record PortfolioPlanResult(Guid PlanId, DateOnly TargetSession, IReadOnlyList<string> Tickers,
    bool Created, int Revision)
{
    public int Count => Tickers.Count;
}
public sealed record PortfolioPick(string? Ticker, decimal Confidence, string? Reason, decimal Trigger,
    decimal MaxEntry, string? StopEvidenceId, int MaxQuantity);
