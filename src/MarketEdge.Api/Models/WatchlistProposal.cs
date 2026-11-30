using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

internal sealed record WatchlistProposal(Guid Id, Guid PortfolioId, Guid PlanId, Guid PlannerId, string SnapshotId,
    string RequestHash, string MaterialKey, int BaseRevision, bool IsIntraday, DateOnly TargetSession,
    DateOnly LastAllowedSession, DateTimeOffset ValidUntil, DateTimeOffset SavedAt, string PicksJson);
internal sealed record SavedWatchPick(PortfolioPick Pick, decimal Stop, string SetupKey);
internal sealed record WatchlistPromotion(Guid Id, Guid PortfolioId, Guid PlanId, Guid ProposalId, string SubsetHash,
    int Revision, DateTimeOffset At, string ReceiptJson);
internal sealed record WatchlistPromotionItem(Guid PortfolioId, Guid PlanId, string Ticker, Guid PromotionId);

public sealed record SavedWatchlistProposal(Guid ProposalId, Guid PortfolioId, Guid PlanId, DateOnly TargetSession,
    DateOnly LastAllowedSession, IReadOnlyList<string> Tickers)
{
    public bool Published => false;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApproveWatchPicks(IReadOnlyList<string>? Tickers);
public sealed record WatchlistPromotionReceipt(Guid ReceiptId, Guid ProposalId, Guid PortfolioId, Guid PlanId,
    DateOnly TargetSession, IReadOnlyList<string> Added, IReadOnlyList<string> AlreadyWaiting,
    IReadOnlyList<string> ResultingWatchlist, int Revision);
