namespace MarketEdge.Api.Models;

// Historical promotion times determine which candles can count toward a watchlist entry.
internal sealed record WatchlistProposal(Guid Id, Guid PortfolioId, Guid PlanId, Guid PlannerId, string SnapshotId,
    string RequestHash, string MaterialKey, int BaseRevision, bool IsIntraday, DateOnly TargetSession,
    DateOnly LastAllowedSession, DateTimeOffset ValidUntil, DateTimeOffset SavedAt, string PicksJson);
internal sealed record WatchlistPromotion(Guid Id, Guid PortfolioId, Guid PlanId, Guid ProposalId, string SubsetHash,
    int Revision, DateTimeOffset At, string ReceiptJson);
internal sealed record WatchlistPromotionItem(Guid PortfolioId, Guid PlanId, string Ticker, Guid PromotionId);
