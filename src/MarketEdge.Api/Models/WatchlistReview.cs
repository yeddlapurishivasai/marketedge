using System.Text.Json.Serialization;

namespace MarketEdge.Api.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WatchlistReviewDecision(Guid WatchItemId, string Ticker, string Decision, string Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WatchlistReviewSelection(string SnapshotId, Guid PortfolioId, DateOnly TargetSession,
    IReadOnlyList<PortfolioPick> Watchlist, IReadOnlyList<WatchlistReviewDecision> Reviews, IReadOnlyList<string> Priority);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubmitWatchlistReview(string SnapshotId, IReadOnlyList<string> Tickers, WatchlistReviewSelection Selection,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ShortlistedTickers = null);

public sealed record WatchlistReviewResult(string Status, Guid PlanId, Guid PortfolioId, DateOnly TargetSession,
    int Revision, int ReviewedCount, IReadOnlyList<string> Added, IReadOnlyList<string> Retained,
    IReadOnlyList<string> Waiting, IReadOnlyList<string> Suspended, IReadOnlyList<string> Retired,
    IReadOnlyList<string> Unavailable, IReadOnlyList<string> Priority)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TelegramWatchlistRunSummary? RunSummary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ReviewedTickers { get; init; }
}

public sealed record WatchlistReviewRun(Guid Id, Guid PortfolioId, Guid PrincipalId, Guid PlanId,
    DateOnly TargetSession, string SnapshotId, string RequestHash, DateTimeOffset At, string DecisionsJson, string ResultJson);
