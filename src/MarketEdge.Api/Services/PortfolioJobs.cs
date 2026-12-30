using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

internal sealed record WorkerClaim(Guid PortfolioId, Guid JobId, Guid LeaseId, string Kind, DateOnly Session,
    DateTimeOffset? CandleEnd, Guid? AccountId, Guid? ModelId, int? ModelVersion, int BudgetMicroUsd, int Attempt);

public sealed partial class PortfolioService
{
    internal async Task<WorkerClaim?> ClaimJobAsync(PortfolioActor owner, Guid id, bool review, CancellationToken ct) =>
        await MutateAsync<WorkerClaim?>(owner, id, null, async (row, now) =>
        {
            var a = await AutomationRowAsync(row, ct);
            if (a == null) return null;
            if (!await DataOwnerEnabled(row, ct)) return null;
            DateOnly target;
            DateTimeOffset? end = null;
            var kind = review ? "review" : "tick";
            PortfolioWorkerJob? job;
            if (review)
            {
                if (a.ModelId == null) return null;
                var previous = await LatestOpeningAsync(row, now, ct);
                if (previous == null || now < previous.Close) return null;
                var next = NextReviewWindow(previous);
                target = next.Date;
                var due = ReviewTime(previous.Close, next.Open, a.NightlyTime);
                var jobs = db.Set<PortfolioWorkerJob>();
                var tracked = jobs.Local.Any(j => j.PortfolioId == id && j.Session == target && j.Kind == "review");
                job = await jobs.Where(j => j.PortfolioId == id && j.Session == target &&
                    j.Kind == "review").OrderByDescending(j => j.Attempt).FirstOrDefaultAsync(ct);
                // Another worker or a stop command can finish a job that this context queued.
                if (tracked && job != null) await db.Entry(job).ReloadAsync(ct);
                if (job == null && !(a.NightlyEnabled && due <= now)) return null;
                if (job is { Status: not "queued" } or { BudgetMicroUsd: not null }) return null;
                if (job is not { Attempt: > 0 } && await CurrentPlan(row, target).AnyAsync(ct)) return null;
            }
            else
            {
                var current = await PaperEvaluationSessionAsync(row, now, ct);
                if (current == null || row.Market == "india" && a.AccountId == null) return null;
                target = current.Date;
                if (a.Session != target)
                {
                    if (!a.AutoStart || now >= current.Close) return null;
                    a.Session = target;
                    a.StartedAt = current.Open;
                    a.Version++;
                    Event(row, owner, "daily_start", $"Market-open checks started for {target:yyyy-MM-dd}.", now);
                }
                end = PaperEvaluationWindow(current, now);
                if (a.StartedAt == null || end <= a.StartedAt || end <= current.Open) return null;
                job = await db.Set<PortfolioWorkerJob>().SingleOrDefaultAsync(j => j.PortfolioId == id
                    && j.Session == target && j.Kind == "tick" && j.CandleEnd == end, ct);
                if (job != null) return null;
            }

            if (job == null)
            {
                job = new() { Id = Guid.NewGuid(), PortfolioId = id, Kind = kind, Session = target, CandleEnd = end };
                db.Add(job);
            }
            if (review)
            {
                var model = await db.Set<PortfolioModel>().AsNoTracking().SingleOrDefaultAsync(m =>
                    m.Id == a.ModelId && m.TenantId == row.TenantId && m.Enabled, ct);
                if (model == null || job.Version != 0 && job.Version != a.Version)
                {
                    job.Status = "failed";
                    job.Detail = "Model unavailable or settings changed. Check setup before requesting a review.";
                    job.At = now;
                    return null;
                }
                job.ModelId = model.Id;
                job.ModelVersion = model.Version;
                job.InputRate = model.InputRate;
                job.OutputRate = model.OutputRate;
            }
            job.Version = a.Version;
            job.LeaseId = Guid.NewGuid();
            job.LeaseUntil = now.AddMinutes(review ? 12 : 5);
            job.At = now;
            job.Status = "running";
            return new(id, job.Id, job.LeaseId.Value, kind, target, end, a.AccountId, job.ModelId,
                job.ModelVersion, a.BudgetMicroUsd, job.Attempt);
        }, ct);

    private async Task CheckWorkerAsync(PaperPortfolio row, PortfolioActor actor, WorkerClaim claim,
        string? capability, CancellationToken ct)
    {
        var review = claim.Kind == "review";
        if (row.Id != claim.PortfolioId || row.OwnerId != actor.PrincipalId || row.Archived || row.Strategy != "long_swing"
            || (review ? capability != "plan" || actor.WatchlistRunId != claim.JobId : capability != "manualPaperRun"))
            throw Missing();
        var now = clock.GetUtcNow();
        var valid = from j in db.Set<PortfolioWorkerJob>().AsNoTracking()
                    join a in db.Set<PortfolioAutomation>() on j.PortfolioId equals a.PortfolioId
                    where j.Id == claim.JobId && j.PortfolioId == row.Id && a.TenantId == row.TenantId &&
                        j.Kind == claim.Kind && j.Session == claim.Session && j.Attempt == claim.Attempt && j.Status == "running" &&
                        j.LeaseId == claim.LeaseId && j.LeaseUntil > now && j.Version == a.Version
                    select a;
        if (review)
        {
            if (!await valid.AnyAsync(a => a.ModelId == claim.ModelId && db.Set<PortfolioModel>()
                .Any(m => m.Id == a.ModelId && m.TenantId == a.TenantId && m.Enabled && m.Version == claim.ModelVersion), ct)
                || await Openings(row, now).AnyAsync(s => s.Date >= claim.Session || now < s.Close, ct))
                throw Conflict("Watchlist review or model changed, or the review window ended.");
        }
        else
        {
            var current = await PaperEvaluationSessionAsync(row, now, ct);
            if (current == null || current.Date != claim.Session || PaperEvaluationWindow(current, now) != claim.CandleEnd
                || !await valid.AnyAsync(a => a.Session == claim.Session && a.StartedAt < claim.CandleEnd && a.AccountId == claim.AccountId, ct))
                throw Conflict("Paper checks stopped, changed or outside the claimed candle.");
        }
    }

    private async Task<int> ReserveWorkerBudgetAsync(PortfolioActor actor, PaperPortfolio row, CancellationToken ct)
    {
        var claim = actor.Worker ?? throw Missing();
        if ((claim.Attempt == 0 && await db.Set<WatchlistBudgetReservation>()
                .AnyAsync(r => r.PortfolioId == row.Id && r.TargetSession == claim.Session, ct))
            || await db.Set<PortfolioWorkerJob>().Where(j => j.Id == claim.JobId && j.LeaseId == claim.LeaseId &&
                j.Status == "running" && j.BudgetMicroUsd == null)
                .ExecuteUpdateAsync(x => x.SetProperty(j => j.BudgetMicroUsd, claim.BudgetMicroUsd), ct) != 1)
            throw Conflict("This review's model budget is already reserved.");
        return claim.BudgetMicroUsd;
    }

    private async Task RecordWorkerUsageAsync(PortfolioActor actor, AiInferenceUsage usage, CancellationToken ct)
    {
        var claim = actor.Worker ?? throw Missing();
        if (await db.Set<PortfolioWorkerJob>().Where(j => j.Id == claim.JobId && j.LeaseId == claim.LeaseId)
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.InputTokens, j => j.InputTokens + usage.InputTokens)
                .SetProperty(j => j.OutputTokens, j => j.OutputTokens + usage.OutputTokens), ct) != 1)
            throw Conflict("Could not record review usage.");
    }

    // The success receipt and the job must commit together, even if the worker exits immediately afterwards.
    private async Task CompleteWorkerJobAsync(WorkerClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Set<PortfolioWorkerJob>().Where(j => j.Id == claim.JobId && j.LeaseId == claim.LeaseId
                && j.Status == "running" && j.LeaseUntil > now)
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "completed").SetProperty(j => j.At, now), ct) != 1)
            throw Conflict("The portfolio job is no longer current.");
    }
}

public sealed record PortfolioWork(Guid TenantId, Guid OwnerId, Guid Id);

public sealed class PortfolioJobs(Data.MarketEdgeDbContext db, TimeProvider clock, PortfolioService portfolios,
    SwingPortfolioContextService source, BrokerCandles candles, IManualYahooCandle yahoo, IHttpClientFactory clients,
    IDataProtectionProvider protection, ILogger<PortfolioJobs> log)
{
    public async Task<PortfolioWork[]> DiscoverAsync(bool review, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!review)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE portfolio.WorkerHeartbeat WITH (UPDLOCK,SERIALIZABLE) SET [At]={now} WHERE Id=1;
                IF @@ROWCOUNT=0 INSERT portfolio.WorkerHeartbeat(Id,[At]) VALUES (1,{now});
                """, ct);
        var sessions = PortfolioService.TradingSessions(db, now);
        var jobs = db.Set<PortfolioWorkerJob>();
        if (review)
        {
            // A restart must not leave yesterday's manual requests or interrupted jobs running forever.
            await jobs.Where(j => j.Status == "running" && j.LeaseUntil < now ||
                j.Status == "queued" && db.Set<PaperPortfolio>().Any(p => p.Id == j.PortfolioId &&
                    (p.Archived || sessions.Any(s => s.Market == p.Market && s.Date >= j.Session))))
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, "failed")
                    .SetProperty(j => j.Detail, "Worker interrupted or review window closed. Check activity before continuing."), ct);
        }
        return await (from a in db.Set<PortfolioAutomation>().AsNoTracking()
                      join p in db.Set<PaperPortfolio>() on a.PortfolioId equals p.Id
                      where p.TenantId == a.TenantId && p.Strategy == "long_swing" && !p.Archived
                      where review
                          ? a.ModelId != null && (a.NightlyEnabled || jobs.Any(j => j.PortfolioId == p.Id &&
                              j.Kind == "review" && (j.Status == "queued" || j.Status == "running")))
                              && !sessions.Any(s => s.Market == p.Market && s.Close > now)
                          : sessions.Any(s => s.Market == p.Market && s.Close > now.AddMinutes(-5) &&
                              (a.Session == s.Date ? a.StartedAt != null : a.AutoStart))
                      orderby p.Id
                      select new PortfolioWork(p.TenantId, p.OwnerId, p.Id)).ToArrayAsync(ct);
    }

    public async Task RunAsync(PortfolioWork work, bool review, CancellationToken ct)
    {
        var owner = new PortfolioActor(work.TenantId, work.OwnerId);
        var claim = await portfolios.ClaimJobAsync(owner, work.Id, review, ct);
        if (claim == null) return;
        var actor = owner with { Worker = claim, WatchlistRunId = review ? claim.JobId : null };
        string? error = null;
        try
        {
            if (review)
            {
                var model = await db.Set<PortfolioModel>().AsNoTracking().SingleAsync(m => m.Id == claim.ModelId
                    && m.TenantId == work.TenantId && m.Version == claim.ModelVersion && m.Enabled, ct);
                using var http = clients.CreateClient("portfolio-foundry");
                var key = PortfolioProtection.Model(protection, model).Unprotect(model.ProtectedKey);
                await portfolios.RunFoundryReviewAsync(actor, work.Id, model, key, claim.BudgetMicroUsd, http, source, ct);
            }
            else if (await portfolios.RunManualPaperAsync(actor, work.Id, candles, yahoo, source, ct)
                     is not SwingRunResult { Status: "processed" })
                throw new PortfolioError(409, "Candle already processed or no longer available.");
        }
        catch (PortfolioError ex) { error = ex.Message; }
        catch (Exception ex) when (ex is CryptographicException or JsonException or HttpRequestException or InvalidOperationException
            or DbUpdateException or System.Data.Common.DbException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            error = $"Portfolio {claim.Kind} failed ({ex.GetType().Name}). Check data and configuration.";
        }
        if (error == null) return;
        var at = clock.GetUtcNow();
        var detail = error is { Length: > 500 } ? error[..500] : error;
        var failed = await db.Set<PortfolioWorkerJob>().Where(j => j.Id == claim.JobId && j.LeaseId == claim.LeaseId && j.Status == "running")
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "failed")
                .SetProperty(j => j.Detail, detail).SetProperty(j => j.At, at), ct);
        if (failed != 0) log.LogWarning("Portfolio job {JobId} failed: {Reason}", claim.JobId, error);
    }
}
