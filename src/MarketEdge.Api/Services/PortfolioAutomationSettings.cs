using System.Globalization;
using System.Text.Json.Serialization;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AutomationCommand([property: JsonRequired] int Version);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AutomationSettings([property: JsonRequired] int Version, Guid? AccountId, Guid? ModelId,
    decimal BudgetUsd, [property: JsonRequired] bool AutoStart, [property: JsonRequired] bool NightlyEnabled,
    string NightlyTime, Guid[] DestinationIds);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewCommand([property: JsonRequired] int Version, AutomationSettings? Settings = null,
    DateOnly? TargetSession = null, int? ForceAttempt = null);

public sealed record ReviewDelivery(int Total, int Sent, int Pending, DateTimeOffset? LastSentAt);
public sealed record ReviewWindow(DateOnly TargetSession, DateOnly AsOfSession, DateTimeOffset? PublishedAt,
    ReviewDelivery? Telegram);
public sealed record AutomationOutcome(Guid Id, string Status, DateTimeOffset At, string? Detail,
    DateOnly Session, bool BudgetReserved, int Attempt);
public sealed record AutomationView(AutomationSettings Settings, bool MarketOpen, bool Running, bool StoppedToday,
    DateTimeOffset? NextCheck, DateTimeOffset? NextReview, DateTimeOffset? ReviewAvailableAt,
    bool CanReview, bool WorkerOnline, string[] Blockers, AutomationOutcome? Daily, AutomationOutcome? Review,
    ReviewWindow? ReviewWindow);
public sealed record ReviewRequestResult(Guid Id, string Status, DateTimeOffset? At = null, int Attempt = 0);

public sealed partial class PortfolioService
{
    private static PortfolioAutomation Defaults(PaperPortfolio row) => new()
    {
        PortfolioId = row.Id,
        TenantId = row.TenantId,
        NightlyTime = row.Market == "india" ? new(22, 0) : new(5, 0)
    };

    internal static DateTimeOffset? ReviewTime(DateTimeOffset close, DateTimeOffset open, TimeOnly time)
    {
        var ist = TimeSpan.FromMinutes(330);
        var date = DateOnly.FromDateTime(close.ToOffset(ist).DateTime);
        var at = new DateTimeOffset(date.ToDateTime(time), ist);
        if (at <= close) at = at.AddDays(1);
        return at < open ? at : null;
    }

    private Task<PortfolioExchangeSession?> LatestOpeningAsync(PaperPortfolio book, DateTimeOffset now, CancellationToken ct) =>
        Openings(book, now).Where(s => s.Close >= now.AddDays(-10)).OrderByDescending(s => s.Date).FirstOrDefaultAsync(ct);

    private async Task<PortfolioAutomation?> AutomationRowAsync(PaperPortfolio row, CancellationToken ct)
    {
        RequireLegacyMonitorStrategy(row);
        return await db.Set<PortfolioAutomation>().SingleOrDefaultAsync(a =>
            a.PortfolioId == row.Id && a.TenantId == row.TenantId, ct);
    }

    public async Task<AutomationView> AutomationAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var row = await Readable(owner).AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && !p.Archived, ct)
            ?? throw Missing();
        var a = await AutomationRowAsync(row, ct) ?? Defaults(row);
        var now = clock.GetUtcNow();
        var latest = await LatestOpeningAsync(row, now, ct);
        var open = latest?.Close > now ? latest : null;
        var running = open != null && a.Session == open.Date && a.StartedAt.HasValue;
        var blockers = new List<string>();
        var ready = a.Version > 0 && (row.Market == "us" || a.AccountId.HasValue);
        if (!ready) blockers.Add("Save the daily data source to start checking prices.");
        var yahoo = config?.GetValue<bool>("Portfolios:AllowYahooFills") == true;
        if (row.Market == "us" && !yahoo) blockers.Add("Yahoo paper prices are not enabled.");
        if (row.Market == "india" && a.AccountId.HasValue &&
            !await db.BrokerAccounts.AnyAsync(b => b.Id == a.AccountId && b.TenantId == row.TenantId
                && b.OwnerId == row.OwnerId && b.Status == "connected" && b.ExpiresAt > now, ct))
            blockers.Add(yahoo ? "Broker re-login required. Yahoo fallback enabled." : "Broker re-login required.");
        var modelReady = a.ModelId.HasValue && await db.Set<PortfolioModel>().AnyAsync(m =>
            m.Id == a.ModelId && m.TenantId == row.TenantId && m.Enabled, ct);
        var destinations = await db.Set<PortfolioSubscription>().Where(s => s.PortfolioId == id)
            .Select(s => s.DestinationId).ToArrayAsync(ct);
        var online = await db.Set<PortfolioHeartbeat>().AnyAsync(h => h.Id == 1 && h.At >= now.AddMinutes(-2), ct);
        var settings = new AutomationSettings(a.Version, row.OwnerId == owner.PrincipalId ? a.AccountId : null, a.ModelId, a.BudgetMicroUsd / 1_000_000m,
            a.AutoStart, a.NightlyEnabled, a.NightlyTime.ToString("HH:mm", CultureInfo.InvariantCulture), destinations);
        var jobs = db.Set<PortfolioWorkerJob>().AsNoTracking().Where(j => j.PortfolioId == id);
        Task<AutomationOutcome?> Last(string kind) => jobs.Where(j => j.Kind == kind)
            .OrderByDescending(j => j.Session).ThenByDescending(j => j.Attempt).ThenByDescending(j => j.At)
            .Select(j => new AutomationOutcome(j.Id, j.Status, j.At, j.Detail, j.Session, j.BudgetMicroUsd != null, j.Attempt))
            .FirstOrDefaultAsync(ct);
        var review = await Last("review");
        ReviewWindow? window = null;
        var canReview = false;
        DateTimeOffset? nextReview = null;
        if (latest != null)
        {
            var target = NextReviewWindow(latest);
            var current = review?.Session == target.Date ? review : null;
            var published = await CurrentPlan(row, target.Date).Select(p => (DateTimeOffset?)p.At).SingleOrDefaultAsync(ct);
            if (open == null)
            {
                var delivery = current is { Status: "completed" }
                    ? (await ReviewDeliveriesAsync(id, [current.Id], ct)).GetValueOrDefault(current.Id)
                    : null;
                window = new(target.Date, latest.Date, published, delivery);
                canReview = modelReady && published == null &&
                    current is null or { Status: "failed", BudgetReserved: false };
            }
            if (a.NightlyEnabled && modelReady && published == null && current == null)
            {
                nextReview = ReviewTime(latest.Close, target.Open, a.NightlyTime);
                if (nextReview == null) blockers.Add("Choose a nightly time between market close and the next open.");
                else if (nextReview < now) nextReview = now;
            }
        }
        DateTimeOffset? check = running ? CurrentWindow(open!, now).AddMinutes(5) : null;
        return new(settings, open != null, running, open != null && a.Session == open.Date && !running,
            check, nextReview, open?.Close, canReview, online, blockers.ToArray(),
            await Last("tick"), review, window);
    }

    private IQueryable<PortfolioPlan> CurrentPlan(PaperPortfolio row, DateOnly target) =>
        db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.PortfolioId == row.Id && p.Active
            && p.ProfileVersion == row.ProfileVersion && p.TargetSession == target);

    public async Task<AutomationView> SaveAutomationAsync(PortfolioActor owner, Guid id, AutomationSettings request, CancellationToken ct)
    {
        await MutateAsync(owner, id, null, (row, now) => ApplySettingsAsync(owner, row, request, now, ct), ct);
        return await AutomationAsync(owner, id, ct);
    }

    private async Task<PortfolioAutomation> ApplySettingsAsync(PortfolioActor owner, PaperPortfolio row,
        AutomationSettings request, DateTimeOffset now, CancellationToken ct)
    {
        var id = row.Id;
        var a = await AutomationRowAsync(row, ct) ?? Defaults(row);
        if (owner.PrincipalId != row.OwnerId)
        {
            if (request.AccountId.HasValue) throw new PortfolioError(403, "Only the data owner may choose a read account.");
            request = request with { AccountId = a.AccountId };
        }
        if (a.Version != request.Version) throw Conflict("Settings changed. Refresh before saving.");
        if (request.BudgetUsd <= 0 || request.BudgetUsd > int.MaxValue / 1_000_000m ||
            decimal.Round(request.BudgetUsd, 6) != request.BudgetUsd)
            throw Invalid("Enter a positive USD review budget with at most six decimal places (maximum 2147.483647).");
        if (!TimeOnly.TryParseExact(request.NightlyTime, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) throw Invalid("Enter an IST time in HH:mm format.");
        var hours = RegularHours(row.Market, ExchangeDay(row.Market, now));
        if (request.NightlyEnabled && ReviewTime(hours.Close, NextReviewWindow(hours).Open, time) == null)
            throw Invalid("Choose an IST time after market close and before the next open.");
        if (request.ModelId is { } model && !await db.Set<PortfolioModel>().AnyAsync(m =>
            m.Id == model && m.Enabled && m.TenantId == row.TenantId, ct))
            throw Invalid("Choose an enabled model.");
        if (request.AccountId is { } account && (row.Market != "india" || !await db.BrokerAccounts.AnyAsync(b =>
            b.TenantId == row.TenantId && b.OwnerId == row.OwnerId && b.Market == row.Market && b.Id == account
            && (a.AccountId == account || b.Status == "connected" && b.ExpiresAt > now), ct)))
            throw Invalid("Choose one of your connected accounts.");
        if (a.Version == 0) db.Add(a);
        a.AccountId = request.AccountId;
        a.ModelId = request.ModelId;
        a.BudgetMicroUsd = (int)(request.BudgetUsd * 1_000_000m);
        a.NightlyTime = time;
        a.NightlyEnabled = request.NightlyEnabled;
        a.AutoStart = request.AutoStart;
        a.Version++;
        var session = await OpenSessionAsync(row, now, ct);
        if (session != null && a.AutoStart && a.Session != session.Date && (row.Market == "us" || a.AccountId.HasValue))
        {
            a.Session = session.Date;
            a.StartedAt = now;
        }
        if (row.Market == "india" && a.AccountId == null && session != null && a.Session == session.Date && a.StartedAt != null)
            throw Invalid("Stop daily trading before removing the read account.");
        await SaveTopicsAsync(row, request.DestinationIds, ct);
        Event(row, owner, "automation_settings", "Updated paper trading and watchlist settings.", now);
        return a;
    }

    private async Task SaveTopicsAsync(PaperPortfolio row, Guid[] ids, CancellationToken ct)
    {
        if (ids == null) throw Invalid("Send the selected topics.");
        if (ids.Length != 0 && await (from d in db.Set<PortfolioDestination>()
                                      join bot in db.Set<PortfolioBot>() on d.TenantId equals bot.TenantId
                                      where d.TenantId == row.TenantId && ids.Contains(d.Id) && d.Enabled && d.BotVersion == bot.Version
                                      select d.Id).CountAsync(ct) != ids.Length) throw Invalid("Choose distinct verified Telegram topics.");
        var id = row.Id;
        var existing = await db.Set<PortfolioSubscription>().Where(s => s.PortfolioId == id).ToListAsync(ct);
        db.RemoveRange(existing.Where(s => !ids.Contains(s.DestinationId)));
        foreach (var dest in ids.Except(existing.Select(s => s.DestinationId)))
            db.Add(new PortfolioSubscription(row.TenantId, id, dest, Guid.NewGuid()));
    }

    public async Task<AutomationView> DailyAsync(PortfolioActor owner, Guid id, AutomationCommand request,
        bool start, CancellationToken ct)
    {
        await MutateAsync(owner, id, null, async (row, now) =>
        {
            var session = await OpenSessionAsync(row, now, ct) ?? throw Conflict("Daily controls are available only during verified trading hours.");
            var a = await AutomationRowAsync(row, ct) ?? throw Conflict("Save portfolio setup first.");
            if (a.Session == session.Date && a.StartedAt.HasValue == start) return false;
            if (a.Version != request.Version) throw Conflict("Daily controls changed. Refresh and retry.");
            if (start && row.Market == "india" && !a.AccountId.HasValue) throw Conflict("Select a read account first.");
            if (start && row.Market == "us" && config?.GetValue<bool>("Portfolios:AllowYahooFills") != true)
                throw Conflict("Yahoo paper prices are not enabled.");
            a.Session = session.Date;
            a.StartedAt = start ? now : null;
            a.Version++;
            if (!start)
                await db.Set<PortfolioWorkerJob>().Where(j => j.PortfolioId == id && j.Kind == "tick"
                    && j.Session == session.Date && j.Status == "running")
                    .ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, "stopped")
                        .SetProperty(j => j.At, now).SetProperty(j => j.Detail, "Daily checks stopped by owner."), ct);
            Event(row, owner, start ? "daily_start" : "daily_stop", $"Daily checks {(start ? "started" : "stopped")} for {session.Date:yyyy-MM-dd}.", now);
            return true;
        }, ct);
        return await AutomationAsync(owner, id, ct);
    }

    public Task<ReviewRequestResult> StopReviewAsync(PortfolioActor owner, Guid id, Guid jobId, CancellationToken ct) =>
        MutateAsync<ReviewRequestResult>(owner, id, null, async (row, now) =>
        {
            RequireLegacyMonitorStrategy(row);
            var jobs = db.Set<PortfolioWorkerJob>().Where(j => j.PortfolioId == id && j.Id == jobId && j.Kind == "review");
            // Publication takes the same portfolio lock. A stopped claim cannot fund another
            // call or commit a watchlist, and the existing budget reservation stays spent.
            var stopped = await jobs.Where(j => j.Status == "queued" || j.Status == "running")
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, "stopped")
                    .SetProperty(j => j.At, now).SetProperty(j => j.Detail, "Stopped by owner. No watchlist published."), ct);
            if (stopped == 1)
                Event(row, owner, "watchlist_review_stopped", "Stopped the current watchlist review. Nightly schedule unchanged.", now);
            else
            {
                var status = await jobs.Select(j => j.Status).SingleOrDefaultAsync(ct) ?? throw Missing();
                if (status != "stopped") throw Conflict("This review has already finished. Refresh to see its result.");
            }
            return new(jobId, "stopped");
        }, ct);

    public Task<ReviewRequestResult> QueueReviewAsync(PortfolioActor owner, Guid id, ReviewCommand request, CancellationToken ct) =>
        MutateAsync<ReviewRequestResult>(owner, id, null, async (row, now) =>
        {
            if (await OpenSessionAsync(row, now, ct) is { } session)
                throw Conflict($"Run now is available after market close at {session.Close:O}.");
            var (_, upcoming) = await PlanningSessionsAsync(row, now, ct, null);
            var target = upcoming.Date;
            if (request.TargetSession.HasValue && request.TargetSession != target)
                throw Conflict("The next trading day changed. Refresh before running.");
            // Stop and completion use ExecuteUpdate, which bypasses the change tracker.
            var reviews = db.Set<PortfolioWorkerJob>().AsNoTracking().Where(j => j.PortfolioId == id && j.Kind == "review");
            var prior = await reviews.Where(j => j.Session == target).OrderByDescending(j => j.Attempt).FirstOrDefaultAsync(ct);
            var plan = await CurrentPlan(row, target).SingleOrDefaultAsync(ct);
            var force = request.ForceAttempt.HasValue;
            // The owner confirms one specific next attempt. A second tab or a replay of
            // that command must never turn into another paid run, even after completion.
            if (request.ForceAttempt is { } attempt)
            {
                if (!request.TargetSession.HasValue || attempt < 1)
                    throw Invalid("Confirm the review session and a positive rerun number.");
                if (prior?.Attempt == attempt)
                {
                    if (request.Settings != null || prior.Version != request.Version)
                        throw Conflict("This rerun was already requested. Refresh to check its settings and status.");
                    return new(prior.Id, prior.Status, prior.At, prior.Attempt);
                }
                if ((prior == null && plan == null) || attempt != (prior?.Attempt ?? 0) + 1)
                    throw Conflict("The latest review changed. Refresh before requesting another run.");
            }
            if (prior?.Status is "queued" or "running")
            {
                if (force || request.Settings != null || prior.Version != request.Version)
                    throw Conflict("A review is already in progress. Refresh to see its status.");
                return new(prior.Id, prior.Status, prior.At, prior.Attempt);
            }
            if (await reviews.AnyAsync(j => j.Session != target && (j.Status == "queued" || j.Status == "running"), ct))
                throw Conflict("Another review is still active for this portfolio.");
            if (!force && prior?.Status == "stopped")
                throw Conflict("This review was stopped. Confirm a force run to start again.");
            PortfolioAutomation a;
            if (request.Settings is { } settings)
            {
                if (settings.Version != request.Version)
                    throw Conflict("Settings changed. Refresh before saving.");
                if (!settings.ModelId.HasValue) throw Invalid("Select an enabled model for this review.");
                a = await ApplySettingsAsync(owner, row, settings, now, ct);
                await db.SaveChangesAsync(ct);
            }
            else
            {
                a = await AutomationRowAsync(row, ct) ?? throw Conflict("Save model and budget first.");
                if (a.Version != request.Version) throw Conflict("Settings changed. Refresh before requesting a review.");
            }
            if (!force)
            {
                if (plan != null) return new(plan.Id, "already_reviewed", plan.At, prior?.Attempt ?? 0);
                if (prior != null && prior.Status != "failed") return new(prior.Id, prior.Status, prior.At, prior.Attempt);
                if (prior?.BudgetMicroUsd != null || prior?.Attempt > 0)
                    throw Conflict("Confirm a force run to start another review.");
            }
            if (!await db.Set<PortfolioModel>().AnyAsync(m => m.Id == a.ModelId && m.TenantId == row.TenantId && m.Enabled, ct))
                throw Conflict("Select an enabled model for this review.");
            if (!force && prior != null)
            {
                var changed = await reviews.Where(j => j.Id == prior.Id && j.Status == "failed" && j.BudgetMicroUsd == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(j => j.Version, a.Version).SetProperty(j => j.Status, "queued")
                        .SetProperty(j => j.Detail, (string?)null).SetProperty(j => j.At, now), ct);
                if (changed != 1) throw Conflict("The review changed. Refresh before retrying.");
                return new(prior.Id, "queued", now);
            }
            var job = new PortfolioWorkerJob
            {
                Id = Guid.NewGuid(), PortfolioId = id, Kind = "review", Session = target,
                Attempt = request.ForceAttempt ?? 0, Version = a.Version, At = now
            };
            db.Add(job);
            return new(job.Id, job.Status, job.At, job.Attempt);
        }, ct);
}
