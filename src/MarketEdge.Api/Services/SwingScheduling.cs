using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private const int DefaultPostCloseMinutes = 60;

    internal static DateTimeOffset FixedWatchlistTime(string market, DateOnly exchangeSession)
    {
        var (date, time) = market switch {
            "india" => (exchangeSession, new TimeOnly(22, 0)),
            "us" => (exchangeSession.AddDays(1), new TimeOnly(5, 0)),
            _ => throw new ArgumentOutOfRangeException(nameof(market))
        };
        return new DateTimeOffset(date.ToDateTime(time), TimeSpan.FromMinutes(330));
    }

    private string? WatchlistClockIst(PaperPortfolio row) =>
        AzureSwingBinding.For(config, row) is null ? null : row.Market == "india" ? "22:00" : "05:00";

    public async Task<SwingScheduleView> GetSwingScheduleAsync(PortfolioActor actor, Guid id, string? lane, CancellationToken ct)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == actor.TenantId, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, lane, ct);
        if (row.Archived) throw Missing();
        RequireLegacyMonitorStrategy(row);
        var setting = await db.Set<SwingSchedule>().AsNoTracking().SingleOrDefaultAsync(x => x.PortfolioId == id, ct);
        return await ScheduleViewAsync(row, setting, lane, clock.GetUtcNow(), ct);
    }

    public Task<SwingScheduleView> SetSwingScheduleAsync(PortfolioActor owner, Guid id, SetSwingSchedule request, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            RequireLegacyMonitorStrategy(row);
            if (request.PostCloseDelayMinutes is < 1 or > 240) throw Invalid("Choose a post-close delay of 1–240 minutes.");
            var setting = await db.Set<SwingSchedule>().SingleOrDefaultAsync(x => x.PortfolioId == id, ct);
            if ((setting?.Version ?? 0) != request.Version) throw Conflict("Schedule settings changed. Refresh first.");
            if (WatchlistClockIst(row) != null && request.PostCloseDelayMinutes != (setting?.PostCloseDelayMinutes ?? DefaultPostCloseMinutes))
                throw Invalid("This portfolio uses a fixed IST watchlist time, not a post-close delay.");
            if ((setting?.Enabled ?? false) != request.Enabled || (setting?.PostCloseDelayMinutes ?? DefaultPostCloseMinutes) != request.PostCloseDelayMinutes)
            {
                if (setting is null) db.Add(setting = new SwingSchedule { PortfolioId = id });
                setting.Enabled = request.Enabled;
                setting.PostCloseDelayMinutes = request.PostCloseDelayMinutes;
                setting.ChangedAt = now;
                setting.Version++;
                Event(row, owner, "schedule_settings", request.Enabled ? "Enabled scheduled paper runs." : "Disabled scheduled paper runs.", now);
            }
            return await ScheduleViewAsync(row, setting, null, now, ct);
        }, ct);

    public async Task<object> EmbeddedScheduleAsync(PortfolioActor actor, Guid id, CancellationToken ct)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == actor.TenantId, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "embeddedSchedule", ct);
        var setting = await db.Set<SwingSchedule>().AsNoTracking().SingleOrDefaultAsync(s => s.PortfolioId == id, ct);
        var now = clock.GetUtcNow();
        var next = new List<SwingOpportunity>();
        if (setting is { Enabled: true })
        {
            var windows = (await OpportunitiesAsync(row, setting, null, now, ct)).Where(w => w.ExpiresAt > now).ToArray();
            if (windows.Length != 0)
            {
                var first = windows.Min(w => w.Session);
                var used = await db.Set<SwingScheduleJob>().AsNoTracking().Where(j => j.PortfolioId == id && j.Session >= first)
                    .Select(j => new { j.Session, j.Slot }).ToListAsync(ct);
                next.AddRange(windows.Where(w => !used.Any(j => j.Session == w.Session && j.Slot == w.Slot))
                    .GroupBy(w => w.Slot).Select(g => g.MinBy(w => w.DueAt)!).OrderBy(w => w.DueAt));
            }
        }
        return new { portfolioId = id, row.Market, enabled = setting?.Enabled == true, version = setting?.Version ?? 0, watchlistClockIst = WatchlistClockIst(row),
            checkedAt = now, next, dryRun = true, claims = 0, inferenceCalls = 0, tradingWrites = 0 };
    }

    public Task<SwingClaimResponse> ClaimSwingJobAsync(PortfolioActor actor, Guid id, string lane,
        ClaimSwingSchedule request, CancellationToken ct, bool embedded = false) =>
        MutateAsync(actor, id, embedded ? "embeddedSchedule" : lane, async (row, now) =>
        {
            RequireLegacyMonitorStrategy(row);
            if (request.Market != row.Market) throw Conflict("Worker's bound market differs from the portfolio.");
            var setting = await db.Set<SwingSchedule>().AsNoTracking().SingleOrDefaultAsync(x => x.PortfolioId == id, ct);
            if (setting is not { Enabled: true }) return new SwingClaimResponse(null);
            var windows = await OpportunitiesAsync(row, setting, lane, now, ct, todayOnly: true);
            var active = windows.SingleOrDefault(x => x.DueAt <= now && now < x.ExpiresAt);
            if (active is null || await db.Set<SwingScheduleJob>().AnyAsync(x => x.PortfolioId == id &&
                    x.Session == active.Session && x.Slot == active.Slot, ct))
                return new SwingClaimResponse(null);
            // Claim before any provider I/O; no takeover of an ambiguous/paid attempt.
            var job = new SwingScheduleJob { Id = Guid.NewGuid(), PrincipalId = actor.PrincipalId, PortfolioId = id,
                Session = active.Session, Slot = active.Slot, Version = setting.Version, DueAt = active.DueAt,
                ExpiresAt = active.ExpiresAt, StartedAt = now, Status = "running" };
            db.Add(job);
            return new SwingClaimResponse(new(job.Id, id, row.Market, active));
        }, ct);

    private static bool LaneMatches(string? lane, string slot) => lane switch
    {
        null => true, "plan" => slot == "watchlist", "execute" => slot is "morning" or "afternoon", _ => false
    };

    public Task FinishSwingJobAsync(PortfolioActor actor, Guid id, string lane, FinishSwingSchedule request, CancellationToken ct, bool embedded = false) =>
        MutateAsync(actor, id, embedded ? "embeddedSchedule" : lane, async (_, now) =>
        {
            if (request.Status is not ("succeeded" or "failed") || request.Status == "succeeded" && request.ErrorCode != null
                || request.Status == "failed" && request.ErrorCode is not ("window_elapsed" or "planner_blocked"
                    or "swing_blocked" or "market_data_unavailable" or "binding_mismatch" or "invalid_receipt"
                    or "budget_blocked" or "provider_unavailable" or "auth_unavailable" or "api_unavailable"))
                throw Invalid("Invalid schedule completion.");
            var job = await db.Set<SwingScheduleJob>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.Id == request.JobId
                && x.PrincipalId == actor.PrincipalId, ct) ?? throw Missing();
            if (!LaneMatches(lane, job.Slot)) throw Missing();
            if (job.Status != "running")
            {
                if (job.Status != request.Status || job.ErrorCode != request.ErrorCode) throw Conflict("Job is already terminal.");
                return true;
            }
            job.Status = request.Status;
            job.ErrorCode = request.ErrorCode;
            job.FinishedAt = now;
            return true;
        }, ct);

    private async Task CheckScheduleFenceAsync(PaperPortfolio row, Guid principal, Guid jobId, string lane, DateTimeOffset now, CancellationToken ct)
    {
        var active = await (from job in db.Set<SwingScheduleJob>().AsNoTracking()
            join setting in db.Set<SwingSchedule>().AsNoTracking() on job.PortfolioId equals setting.PortfolioId
            where job.Id == jobId && job.PortfolioId == row.Id && job.PrincipalId == principal && job.Status == "running"
                && setting.Enabled && job.Version == setting.Version && job.DueAt <= now && now < job.ExpiresAt
            select new { Job = job, Setting = setting }).SingleOrDefaultAsync(ct);
        if (row.Archived || active is null || !LaneMatches(lane == "manualPaperRun" ? "execute" : lane, active.Job.Slot))
            throw Conflict("Scheduled job is disabled, expired, changed, or not bound to this principal.");
        var windows = await OpportunitiesAsync(row, active.Setting, lane == "manualPaperRun" ? "execute" : lane, now, ct, todayOnly: true);
        if (!windows.Any(x => x.Session == active.Job.Session && x.Slot == active.Job.Slot && x.DueAt == active.Job.DueAt))
            throw Conflict("Verified exchange session changed.");
    }

    private async Task<List<SwingOpportunity>> OpportunitiesAsync(PaperPortfolio row, SwingSchedule setting, string? lane,
        DateTimeOffset now, CancellationToken ct, bool todayOnly = false)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(row.Market == "india" ? "Asia/Kolkata" : "America/New_York");
        DateOnly LocalDay(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime);
        var today = LocalDay(now);
        var from = todayOnly ? today : today.AddDays(-62);
        var through = todayOnly ? today : today.AddDays(62);
        var sessions = await Calendar(row).Where(s => s.Date >= from && s.Date <= through && s.VerifiedAt <= now)
            .OrderBy(s => s.Date).ToListAsync(ct);
        var results = new List<SwingOpportunity>();
        var fixedClock = WatchlistClockIst(row) != null;
        foreach (var s in sessions)
        {
            if (LocalDay(s.Open) != s.Date || LocalDay(s.Close) != s.Date || (s.Close - s.Open).TotalMinutes is < 65 or > 720)
                continue;
            void Add(string slot, DateTimeOffset due)
            {
                if (!LaneMatches(lane, slot) || LocalDay(due.AddMinutes(5).AddTicks(-1)) != s.Date
                    || due < setting.ChangedAt) return;
                results.Add(new(s.Date, slot, due.ToUniversalTime(), due.AddMinutes(5).ToUniversalTime()));
            }
            Add("morning", s.Open.AddMinutes(30));
            Add("afternoon", s.Close.AddMinutes(-30));
            var planningTime = fixedClock ? FixedWatchlistTime(row.Market, s.Date) : s.Close.AddMinutes(setting.PostCloseDelayMinutes);
            if (planningTime > s.Close) Add("watchlist", planningTime);
        }
        return results;
    }

    private async Task<SwingScheduleView> ScheduleViewAsync(PaperPortfolio row, SwingSchedule? setting, string? lane,
        DateTimeOffset now, CancellationToken ct)
    {
        var history = db.Set<SwingScheduleJob>().AsNoTracking().Where(x => x.PortfolioId == row.Id);
        if (lane != null) history = history.Where(x => lane == "plan" ? x.Slot == "watchlist" : x.Slot != "watchlist");
        var jobs = await history.OrderByDescending(x => x.DueAt).ThenByDescending(x => x.Id)
            .Take(lane is null ? 20 : 1).ToListAsync(ct);
        SwingJobStatus Describe(SwingScheduleJob job)
        {
            var stopped = job.Status == "running" && (job.ExpiresAt <= now || job.Version != setting?.Version);
            return new(job.Session, job.Slot, job.DueAt, job.ExpiresAt, stopped ? "failed" : job.Status,
                job.StartedAt, job.FinishedAt, stopped ? "worker_interrupted_or_unconfirmed" : job.ErrorCode);
        }
        var attempts = jobs.Select(Describe).ToArray();
        var recent = lane is null ? attempts : null;
        var latest = attempts.FirstOrDefault();
        var last = latest;
        if (setting is not { Enabled: true })
            return new(false, setting?.PostCloseDelayMinutes ?? DefaultPostCloseMinutes, setting?.Version ?? 0, "disabled", last, null, [], recent, WatchlistClockIst(row));
        var blockers = new List<string>();
        var grants = db.Set<PortfolioGrant>().AsNoTracking().Where(g => g.PortfolioId == row.Id);
        var azureWorkers = AzureSwingBinding.For(config, row);
        if (azureWorkers is null && lane != "execute" && !await grants.AnyAsync(g => g.CanPlan && !g.CanExecute, ct))
            blockers.Add("missing_dedicated_planner_grant");
        if (azureWorkers is null && lane != "plan" && !await grants.AnyAsync(g => g.CanExecute && !g.CanPlan, ct))
            blockers.Add("missing_dedicated_executor_grant");
        var windows = await OpportunitiesAsync(row, setting, lane, now, ct);
        var missed = windows.LastOrDefault(x => x.ExpiresAt <= now && (latest is null || x.DueAt > latest.DueAt)
            && (latest?.Session != x.Session || latest.Slot != x.Slot));
        if (missed is not null)
            last = new(missed.Session, missed.Slot, missed.DueAt, missed.ExpiresAt, "missed", null, null, "no_worker_claim");
        var candidates = windows.Where(x => x.ExpiresAt > now).ToList();
        // A changed delay/calendar can shift a consumed natural key into the future.
        var consumed = candidates.Count == 0 ? [] : await history.Where(x => x.Session >= candidates[0].Session)
            .Select(x => new { x.Session, x.Slot }).ToListAsync(ct);
        var next = candidates.FirstOrDefault(x => !consumed.Any(c => c.Session == x.Session && c.Slot == x.Slot));
        var status = blockers.Count != 0 ? "error" : last?.Status == "running" ? "running" : last?.Status is "failed" or "missed" ? "error"
            : next is null ? "calendar_unavailable" : "ready";
        return new(true, setting.PostCloseDelayMinutes, setting.Version, status, last, next, blockers, recent, WatchlistClockIst(row));
    }
}
