using System.Globalization;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record PortfolioMonitor(DateTimeOffset AsOf, bool WorkerOnline, bool MarketOpen,
    PortfolioMonitorRow[] Portfolios, bool ReadOnly = false);

public sealed record NightlyRun(AutomationOutcome Job, string? Model, string? Stage, ReviewDelivery? Telegram);
public sealed record NightlyRunPage(NightlyRun[] Runs, string? NextBefore);

public sealed record PortfolioMonitorRow(Guid Id, string Name, string Strategy, int Revision, int Positions,
    int Watchlist, int Version, bool AutoStart, bool CanStart, DateTimeOffset? StartedAt, bool StoppedToday,
    DateTimeOffset? NextCheck, AutomationOutcome? Daily, string? Model, bool NightlyEnabled, string? NightlyTime,
    AutomationOutcome? Review, string? ReviewStage, bool ReviewStopped,
    string? ScalpingStatus = null, decimal? TodayPoints = null);

public sealed partial class PortfolioService
{
    private static string? ReviewStage(string status, bool reserved, long inputTokens) =>
        status != "running" ? null : !reserved ? "Preparing market data"
            : inputTokens == 0 ? "Analyzing candidates" : "Reviewing selections";

    private async Task<Dictionary<Guid, ReviewDelivery>> ReviewDeliveriesAsync(Guid id, Guid[] jobIds, CancellationToken ct)
    {
        if (jobIds.Length == 0) return [];
        return await db.Set<PortfolioNotificationPart>().Where(p => p.PortfolioId == id && jobIds.Contains(p.EventId))
            .GroupBy(p => p.EventId)
            .Select(g => new
            {
                Id = g.Key, Total = g.Count(), Sent = g.Count(p => p.Status == "sent"),
                Pending = g.Count(p => p.Status == "pending" || p.Status == "sending"),
                LastSentAt = g.Max(p => p.Status == "sent" ? (DateTimeOffset?)p.At : null)
            })
            .ToDictionaryAsync(g => g.Id, g => new ReviewDelivery(g.Total, g.Sent, g.Pending, g.LastSentAt), ct);
    }

    public async Task<NightlyRunPage> NightlyRunsAsync(PortfolioActor owner, Guid id, string? before, CancellationToken ct)
    {
        const int pageSize = 10;
        var book = await Readable(owner).AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) ?? throw Missing();
        RequireLegacyMonitorStrategy(book);
        var jobs = db.Set<PortfolioWorkerJob>().AsNoTracking().Where(j => j.PortfolioId == id && j.Kind == "review");
        if (before != null)
        {
            var parts = before.Split(':', 2);
            var attempt = 0;
            if (!DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var session)
                || session == default || parts.Length == 2 && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out attempt))
                throw Invalid("Use the previous page's run cursor.");
            jobs = jobs.Where(j => j.Session < session || j.Session == session && j.Attempt < attempt);
        }
        var rows = await jobs.OrderByDescending(j => j.Session).ThenByDescending(j => j.Attempt).Take(pageSize + 1)
            .Select(j => new
            {
                j.Id, j.Status, j.At, j.Detail, j.Session, j.Attempt, j.InputTokens, Reserved = j.BudgetMicroUsd != null,
                Model = db.Set<PortfolioModel>().Where(m => m.TenantId == owner.TenantId && m.Id == j.ModelId
                    && m.Version == j.ModelVersion).Select(m => m.Name).FirstOrDefault()
            }).ToListAsync(ct);
        var page = rows.Take(pageSize).ToArray();
        var deliveries = await ReviewDeliveriesAsync(id, page.Where(j => j.Status == "completed").Select(j => j.Id).ToArray(), ct);
        return new(page.Select(j => new NightlyRun(
            new(j.Id, j.Status, j.At, owner.Viewer ? null : j.Detail, j.Session, !owner.Viewer && j.Reserved, j.Attempt),
            owner.Viewer ? null : j.Model, ReviewStage(j.Status, j.Reserved, j.InputTokens),
            owner.Viewer ? null : deliveries.GetValueOrDefault(j.Id))).ToArray(),
            rows.Count > pageSize ? FormattableString.Invariant($"{page[^1].Session:yyyy-MM-dd}:{page[^1].Attempt}") : null);
    }

    public async Task<PortfolioMonitor> MonitorAsync(PortfolioActor owner, string market, CancellationToken ct)
    {
        if (market is not ("india" or "us")) throw Invalid("Choose India or US.");
        var now = clock.GetUtcNow();
        var online = await db.Set<PortfolioHeartbeat>().AnyAsync(h => h.Id == 1 && h.At >= now.AddMinutes(-2), ct);
        var latest = await TradingSessions(db, now).Where(s => s.Market == market && s.Close >= now.AddDays(-10))
            .OrderByDescending(s => s.Date).FirstOrDefaultAsync(ct);
        var open = latest?.Close > now ? latest : null;
        var target = latest == null ? (DateOnly?)null : NextReviewWindow(latest).Date;
        var yahoo = config?.GetValue<bool>("Portfolios:AllowYahooFills") == true;
        var date = ExchangeDay(market, now);
        var jobs = db.Set<PortfolioWorkerJob>().AsNoTracking();
        var rows = await (from p in Readable(owner).AsNoTracking()
            where p.Market == market && !p.Archived
            join settings in db.Set<PortfolioAutomation>() on new { p.TenantId, PortfolioId = p.Id }
                equals new { settings.TenantId, settings.PortfolioId } into configured
            from a in configured.DefaultIfEmpty()
            orderby p.Name, p.Id
            select new
            {
                p.Id, p.Name, p.Strategy, p.Revision, Settings = a,
                Positions = db.Set<PortfolioPosition>().Count(x => x.PortfolioId == p.Id && x.Status == "open"),
                Watchlist = db.Set<PortfolioWatchItem>().Count(x => x.PortfolioId == p.Id && x.Status == "active"),
                Model = db.Set<PortfolioModel>().Where(m => m.TenantId == p.TenantId && m.Id == a.ModelId && m.Enabled)
                    .Select(m => m.Name).FirstOrDefault(),
                Daily = jobs.Where(j => j.PortfolioId == p.Id && j.Kind == "tick")
                    .OrderByDescending(j => j.CandleEnd).Select(j => new AutomationOutcome(j.Id, j.Status, j.At, j.Detail,
                        j.Session, false, j.Attempt)).FirstOrDefault(),
                Review = jobs.Where(j => j.PortfolioId == p.Id && j.Kind == "review")
                    .OrderByDescending(j => j.Session).ThenByDescending(j => j.Attempt).Select(j => new { j.Id, j.Status, j.At, j.Detail, j.Session, j.Attempt,
                        j.BudgetMicroUsd, j.InputTokens }).FirstOrDefault()
            }).ToListAsync(ct);
        var scalpIds = rows.Where(r => r.Strategy == ScalpSession.Strategy).Select(r => r.Id).ToArray();
        var current = await db.Set<ScalpRun>().AsNoTracking().Where(r => scalpIds.Contains(r.PortfolioId) &&
            !r.Simulation && r.Session == date).Select(r => new { r.PortfolioId, r.Status, r.Points, r.OpenTrade })
            .ToDictionaryAsync(r => r.PortfolioId, ct);
        return new(now, online, open != null, rows.Select(r =>
        {
            var a = r.Settings;
            var scalp = current.GetValueOrDefault(r.Id);
            var today = open != null && a?.Session == open.Date;
            var started = today ? a?.StartedAt : null;
            var scalpStatus = scalp?.Status == "stopped" && started != null ? "restarting" : scalp?.Status;
            return new PortfolioMonitorRow(r.Id, r.Name, r.Strategy, r.Revision, scalp?.OpenTrade == true ? 1 : r.Positions, r.Watchlist, a?.Version ?? 0,
                a?.AutoStart == true, open != null && a != null && (market == "india" ? a.AccountId.HasValue :
                    r.Strategy == ScalpSession.Strategy ? ScalpFeed.QqqEnabled(config) : yahoo),
                started, today && started == null, r.Strategy == ScalpSession.Strategy
                    ? scalp?.Status == "running" ? now.AddTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute) : null
                    : started == null ? null : CurrentWindow(open!, now).AddMinutes(5),
                owner.Viewer && r.Daily != null ? r.Daily with { Detail = null } : r.Daily, owner.Viewer ? null : r.Model,
                a?.NightlyEnabled == true, owner.Viewer ? null : a?.NightlyTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                r.Review is { } j ? new(j.Id, j.Status, j.At, owner.Viewer ? null : j.Detail, j.Session, !owner.Viewer && j.BudgetMicroUsd != null, j.Attempt) : null,
                r.Review is { } review ? ReviewStage(review.Status, review.BudgetMicroUsd.HasValue, review.InputTokens) : null,
                r.Review?.Status == "stopped" && r.Review.Session == target, scalpStatus, scalp?.Points);
        }).ToArray(), owner.Viewer);
    }
}
