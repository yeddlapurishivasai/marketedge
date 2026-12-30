using System.Data.Common;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed class ExecutionDispatcher(IDbContextFactory<ExecutionLedger> factory, IServiceScopeFactory scopes,
    LiveTrading policy, MarketEdgeAccess access, TimeProvider clock, ILogger<ExecutionDispatcher> logger) : BackgroundService
{
    internal sealed record Work(Authorization Approval, LiveDecision? Decision, Guid? Intent);

    internal static IQueryable<Work> Entries(ExecutionLedger db, Guid tenant, DateTimeOffset now) =>
        from d in db.Set<LiveDecision>().AsNoTracking()
        join r in db.Set<ScalpRun>() on d.RunId equals r.Id
        join a in db.Set<Authorization>().AsNoTracking() on r.PortfolioId equals a.PortfolioId
        where a.TenantId == tenant && a.SelectionVersion != null &&
            (a.Broker == "zerodha" || a.Broker == "sahi" && a.TargetPercent > 0) &&
            r.Active && !r.Simulation && r.OpenTrade && r.Session == a.SessionDate && r.Status == "running" &&
            d.EntryAt >= now.AddSeconds(-3) && d.EntryAt <= now && d.SignalAt >= now.AddSeconds(-30) &&
            d.SignalAt > a.ApprovedAt && a.RevokedAt == null && a.ExpiresAt > now &&
            !db.Set<ExecutionIntent>().Any(i => i.AuthorizationId == a.Id && i.SignalId == d.Id ||
                i.Active && i.Broker == a.Broker && i.BrokerUserId == a.BrokerUserId)
        select new Work(a, d, null);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PollAsync(true, stoppingToken), PollAsync(false, stoppingToken));

    private async Task PollAsync(bool entries, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                var now = clock.GetUtcNow();
                var query = entries ? Entries(db, access.TenantId, now) :
                    from i in db.Set<ExecutionIntent>().AsNoTracking()
                    join a in db.Set<Authorization>().AsNoTracking() on i.AuthorizationId equals a.Id
                    where i.Active && a.TenantId == access.TenantId && a.SelectionVersion != null &&
                        (i.State != "Reserved" || i.UpdatedAt < now.AddMinutes(-1)) && i.UpdatedAt < now.AddSeconds(-1)
                    select new Work(a, null, i.Id);
                if (!entries || policy.Enabled)
                {
                    var jobs = await query.ToListAsync(ct);
                    await Parallel.ForEachAsync(jobs, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 }, ProcessAsync);
                }
            }
            catch (DbException ex)
            {
                logger.LogError(ex, "Live execution ledger is unavailable.");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            await Task.Delay(entries ? 500 : 1000, ct);
        }
    }

    private async ValueTask ProcessAsync(Work work, CancellationToken ct)
    {
        var a = work.Approval;
        if (!policy.Verified(a.Broker, a.AccountId)) return;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await using var db = await factory.CreateDbContextAsync(ct);
            var route = await db.ConnectedAsync(a.Day, a.AccountId, clock.GetUtcNow(), ct);
            if (route == null || route.UserId != a.BrokerUserId || a.Broker != route.Broker)
            {
                if (work.Intent.HasValue)
                    await db.Set<ExecutionIntent>().Where(i => i.Id == work.Intent && i.Active)
                        .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, "AccountRecoveryRequired"), ct);
                return;
            }
            using var live = new LiveAccount(scope.ServiceProvider, route, a, work.Decision, policy, access, clock);
            if (work.Decision != null && !await live.CurrentAsync(db, ct)) return;
            await live.PrepareAsync(ct);
            var runner = new IndiaExecution(factory, clock, live, live);
            var signal = work.Decision is { } d ? new IndiaSignal(a.Day, d.Id, d.SignalAt, d.Expiry, d.Strike, d.Right, d.LotSize) : null;
            var key = work.Intent is Guid id ? new ExecutionKey(a.Day, a.AccountId, id) : null;
            var result = await runner.RunAsync(a, signal, key, false, ct);
            if (result.State is not ("Protected" or "Flat" or "Unfilled" or "EntryPending" or "Blocked"))
                logger.LogWarning("Live order requires attention: {State}, reference {Intent}", result.State, result.Key?.IntentId);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && (ScalpFeed.InvalidData(error) ||
            error is PortfolioError or DbUpdateException or KeyNotFoundException or JsonException))
        {
            logger.LogWarning("Could not verify live order {Intent}: {Reason}", work.Intent, error.GetType().Name);
        }
    }
}
