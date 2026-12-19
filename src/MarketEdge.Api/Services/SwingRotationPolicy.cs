using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public static class SwingRotationPolicy
{
    public const int MaxOpenPositions = 3;
    public const int ReviewSessions = 5;

    // Permission/freshness of the supplied mark is established by the caller.
    public static bool IsReviewEligible(PortfolioPosition position, int completedSessions, decimal? permittedMark) =>
        position is { Status: "open", Origin: "swing", Direction: "long", InstrumentType: "stock", InitialStop: > 0m }
        && completedSessions >= ReviewSessions && position.InitialStop < position.Entry
        && position.CurrentStop < position.Entry && permittedMark is > 0m
        && permittedMark < position.Entry + (position.Entry - position.InitialStop) / 2m;
}

public sealed partial class PortfolioService
{
    private IQueryable<PortfolioExchangeSession> VerifiedCloses(PaperPortfolio row, DateTimeOffset now) =>
        Calendar(row).Where(s => s.VerifiedAt <= now && s.Close <= now);

    internal Task<int> CompletedSwingSessionsAsync(PaperPortfolio row, DateTimeOffset openedAt, DateTimeOffset now,
        CancellationToken ct) => VerifiedCloses(row, now).CountAsync(s => s.Close > openedAt, ct);

    private sealed record PlanningHolding(PortfolioPosition Position, int CompletedSessions, bool RotationReviewEligible);

    private async Task<List<PlanningHolding>> PlanningHoldingsAsync(PaperPortfolio row, PortfolioExchangeSession latest,
        DateTimeOffset now, CancellationToken ct)
    {
        var closed = VerifiedCloses(row, now);
        // A direct read can race reconciliation of a newly held pending ticker. Do not send it to the model.
        var waiting = db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == row.Id && i.Status == "active");
        var holdings = await SwingPositions(row).AsNoTracking().Where(p => p.Status == "open" && !waiting.Any(i => i.Ticker == p.Ticker))
            .OrderBy(p => p.Ticker)
            .Select(p => new { Position = p, Sessions = closed.Count(s => s.Close > p.OpenedAt) }).ToListAsync(ct);
        var allowYahoo = config?.GetValue<bool>("Portfolios:AllowYahooFills") == true;
        return holdings.Select(h =>
        {
            var p = h.Position;
            // Pre-open, use a stored execution mark from the last available session, never an old entry price.
            var permitted = (p.Source is "zerodha" or "sahi" && row.Market == "india" || p.Source == "yahoo" && allowYahoo)
                && p.MarkAt >= latest.Open && p.MarkAt <= latest.Close && p.MarkAt <= now;
            return new PlanningHolding(p, h.Sessions, SwingRotationPolicy.IsReviewEligible(p, h.Sessions,
                permitted ? p.LastPrice : null));
        }).ToList();
    }
}
