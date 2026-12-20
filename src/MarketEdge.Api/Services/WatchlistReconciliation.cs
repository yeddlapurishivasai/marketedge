using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record WatchlistReconciliation(DateOnly TargetSession, int Revision, int Expired, int Invalidated);

public sealed partial class PortfolioService
{
    // Count prior sessions, not elapsed weekdays: the tenth trading day is still eligible.
    internal static IQueryable<PortfolioWatchItem> UnexpiredItems(MarketEdgeDbContext db, PaperPortfolio row,
        DateOnly session, DateTimeOffset now)
    {
        var days = TradingSessions(db, now);
        return db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == row.Id &&
            (i.LastSession >= session || i.LastSession == null && days.Count(s =>
                s.Market == row.Market && s.Date >= i.FirstSession && s.Date < session) < WatchlistSessions));
    }

    private IQueryable<PortfolioWatchItem> ActiveItems(PaperPortfolio row, DateOnly session, DateTimeOffset now) =>
        UnexpiredItems(db, row, session, now).Where(i => i.Status == "active" && i.FirstSession <= session);

    public Task<WatchlistReconciliation> ReconcilePlanningWatchlistAsync(PortfolioActor actor, Guid id, CancellationToken ct,
        DateOnly? scheduledSession = null) =>
        MutateAsync<WatchlistReconciliation>(actor, id, "plan", async (row, now) =>
        {
            var (previous, upcoming) = await PlanningSessionsAsync(row, now, ct, scheduledSession, actor);
            // A manual preview during the tenth open session must not expire today's tradable item.
            var effective = now < previous.Close ? previous.Date : upcoming.Date;
            var counts = await ReconcileWatchlistAsync(row, actor, effective, now, null, null, ct);
            if (counts.Expired + counts.Invalidated != 0) Bump(row);
            return new(upcoming.Date, row.Revision, counts.Expired, counts.Invalidated);
        }, ct, interactiveWatchlist: scheduledSession is null);

    private sealed record CompletedClose(string Ticker, DateOnly Date, decimal Price);

    private async Task<Dictionary<(Guid, string), DateTimeOffset>> WatchItemAdmissionTimesAsync(
        Guid portfolioId, Guid[] plans, CancellationToken ct)
    {
        var rows = await (from item in db.Set<PortfolioWatchItem>().AsNoTracking()
            join plan in db.Set<PortfolioPlan>() on item.PlanId equals plan.Id
            where item.PortfolioId == portfolioId && plan.PortfolioId == portfolioId && plans.Contains(plan.Id)
            select new { item.PlanId, item.Ticker, At = (from added in db.Set<WatchlistPromotionItem>()
                join promotion in db.Set<WatchlistPromotion>() on added.PromotionId equals promotion.Id
                where added.PortfolioId == portfolioId && added.PlanId == plan.Id && added.Ticker == item.Ticker
                select (DateTimeOffset?)promotion.At).Max() ?? plan.At }).ToListAsync(ct);
        return rows.ToDictionary(x => (x.PlanId, x.Ticker), x => x.At);
    }

    private async Task<(int Expired, int Invalidated)> ReconcileWatchlistAsync(PaperPortfolio row, PortfolioActor actor,
        DateOnly session, DateTimeOffset now, IReadOnlyDictionary<string, PortfolioObservedPrice>? completedWindow,
        List<SwingRunAction>? actions, CancellationToken ct)
    {
        var items = await db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == row.Id && i.Status == "active")
            .OrderBy(i => i.Ticker).ThenBy(i => i.Id).ToArrayAsync(ct);
        if (items.Length == 0) return (0, 0);
        var unresolved = items.Where(i => i.LastSession == null && i.FirstSession <= session).ToArray();
        if (unresolved.Length > 0)
        {
            var first = unresolved.Min(i => i.FirstSession);
            var dates = await Openings(row, now).Where(s => s.Date >= first && s.Date <= session)
                .OrderBy(s => s.Date).Select(s => s.Date).ToArrayAsync(ct);
            foreach (var item in unresolved)
            {
                var start = Array.BinarySearch(dates, item.FirstSession);
                if (start < 0) start = ~start;
                if (start < dates.Length && dates[start] <= session) item.FirstSession = dates[start];
                if (dates.Length - start >= WatchlistSessions)
                    item.LastSession = dates[start + WatchlistSessions - 1];
            }
        }
        var live = items.Where(i => i.FirstSession <= session && (i.LastSession == null || i.LastSession >= session)).ToArray();
        var symbols = live.Select(i => i.Ticker).Distinct().ToArray();
        var held = (await Positions(row).AsNoTracking().Where(p => p.Status == "open" && symbols.Contains(p.Ticker))
            .Select(p => p.Ticker).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var closes = live.Length == 0 ? [] : row.Market == "india"
            ? await CompletedClosesAsync(row, db.IndianBars1D, symbols, live.Min(i => i.FirstSession), session, now, ct)
            : await CompletedClosesAsync(row, db.USBars1D, symbols, live.Min(i => i.FirstSession), session, now, ct);
        var byTicker = closes.ToLookup(c => c.Ticker, StringComparer.OrdinalIgnoreCase);
        var admission = completedWindow is null ? null : await WatchItemAdmissionTimesAsync(row.Id,
            live.Select(i => i.PlanId).Distinct().ToArray(), ct);
        int expired = 0, invalidated = 0;
        foreach (var item in items)
        {
            string reason;
            if (item.LastSession < session)
            {
                item.Status = "expired";
                reason = $"last allowed session {item.LastSession:yyyy-MM-dd}";
                expired++;
            }
            else
            {
                // Do not infer invalidation from a missing scan, missing bar, intraday low, or over-ceiling gap.
                if (item.FirstSession > session) continue;
                if (held.Contains(item.Ticker)) reason = "ticker already held";
                else if (byTicker[item.Ticker].FirstOrDefault(c => c.Date >= item.FirstSession && c.Price <= item.Stop) is { } bar)
                    reason = FormattableString.Invariant($"completed {bar.Date:yyyy-MM-dd} close {bar.Price} <= stop {item.Stop}");
                else if (completedWindow is not null && completedWindow.TryGetValue(item.Ticker, out var quote)
                    && admission!.TryGetValue((item.PlanId, item.Ticker), out var admitted)
                    && admitted <= quote.ObservedAt.AddMinutes(-5) && quote.Price <= item.Stop)
                    reason = FormattableString.Invariant($"completed {quote.Source} window {quote.ObservedAt:O} close {quote.Price} <= stop {item.Stop}");
                else continue;
                item.Status = "invalidated";
                invalidated++;
            }
            Event(row, actor, $"watchlist_{item.Status}", $"{item.Ticker} ({item.Id}): {reason}.", now);
            actions?.Add(new("watchlist", item.Status, item.Ticker, Stop: item.Stop));
        }
        return (expired, invalidated);
    }

    private Task<List<CompletedClose>> CompletedClosesAsync<T>(PaperPortfolio row, IQueryable<T> bars, string[] tickers,
        DateOnly first, DateOnly through, DateTimeOffset now, CancellationToken ct) where T : Bar1DBase =>
        (from bar in bars.AsNoTracking()
         join s in Openings(row, now) on bar.BarDate equals s.Date
         where tickers.Contains(bar.Ticker) && bar.BarDate >= first && bar.BarDate <= through && bar.Close > 0
             && s.Close <= now
         orderby bar.BarDate
         select new CompletedClose(bar.Ticker, bar.BarDate, bar.Close!.Value)).ToListAsync(ct);
}
