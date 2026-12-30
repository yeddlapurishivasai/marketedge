using System.Data;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Controllers;

public sealed record SelectLiveAccount(Guid AccountId, int Lots, Guid? Version);
public sealed record LiveCommand(Guid Version, decimal? TargetPercent = null);

[ApiController, Route("api/portfolios/{id:guid}/execution"), ServiceFilter(typeof(PortfolioExceptionFilter))]
public sealed class ExecutionController(LiveTrading policy, MarketEdgeAccess access, AuthOptions auth,
    TimeProvider clock, IConfiguration config) : ControllerBase
{
    private ExecutionLedger Ledger => HttpContext.RequestServices.GetRequiredService<ExecutionLedger>();
    private IndiaDay Day(Guid id)
    {
        PortfolioIdentity.RequireFeature(config);
        var caller = MarketEdgeAccess.Caller(HttpContext);
        return new(caller.TenantId, caller.PrincipalId, id, PortfolioService.ExchangeDay("india", clock.GetUtcNow()));
    }

    private static PortfolioError ConflictWith(string reason) => new(409, reason);

    private async Task<string?> BlockerAsync(BrokerRoute route, CancellationToken ct)
    {
        var blocker = policy.Blocker(route.Broker, route.AccountId);
        if (blocker != null || route.Broker != "sahi") return blocker;
        var sessions = HttpContext.RequestServices.GetRequiredService<BrokerSessions>();
        try
        {
            var session = await sessions.DataAsync(MarketEdgeAccess.Caller(HttpContext), ct, route.AccountId, requireSahiOrders: true);
            return session.Account.Version == route.SessionVersion ? null : "Broker session changed. Refresh before starting.";
        }
        catch (PortfolioError e) when (e.Status == 403) { return e.Message; }
    }

    private IQueryable<Authorization> Mine(IndiaDay day) => Ledger.Set<Authorization>().Where(a =>
        a.TenantId == day.TenantId && a.OwnerId == day.OwnerId && a.PortfolioId == day.PortfolioId && a.SelectionVersion != null);

    private ValueTask<LiveSelection?> Selection(IndiaDay day, CancellationToken ct) =>
        Ledger.Set<LiveSelection>().FindAsync([day.TenantId, day.OwnerId, day.PortfolioId], ct);

    [HttpGet]
    public async Task<object> Get(Guid id, CancellationToken ct)
    {
        var day = Day(id);
        var now = clock.GetUtcNow();
        if (!await Ledger.EligibleAsync(day, false, ct)) throw new PortfolioError(404, "No execution for this engine.");
        var selected = await Selection(day, ct);
        var mine = Mine(day);
        var today = await mine.SingleOrDefaultAsync(a => a.SessionDate == day.SessionDate, ct);
        var history = await (from i in Ledger.Set<ExecutionIntent>() join a in mine on i.AuthorizationId equals a.Id
                             orderby i.Active descending, i.SignalAt descending
                             select new
                             {
                                 a.Broker, a.AccountId, a.SessionDate, i.Symbol, i.SignalAt, i.State, i.Active, i.Units,
                                 Orders = i.Orders.Select(o => new { o.Leg, o.Status, o.Filled, o.AveragePrice, o.CancelRequestedAt }).ToArray(),
                                 Stop = i.Protection == null ? null : new { i.Protection.Status, i.Protection.Units,
                                     i.Protection.StopTrigger, i.Protection.StopLimit, i.Protection.TargetTrigger }
                             }).Take(50).ToArrayAsync(ct);
        var account = selected == null ? null : await Ledger.ConnectedAsync(day, selected.AccountId, now, ct);
        var blocker = account == null ? "Select and log in to a broker account." : await BlockerAsync(account, ct);
        if (blocker == null && !await Ledger.InSessionAsync(day, now, now, ct))
            blocker = "A verified open India exchange session is required.";
        if (blocker == null && !await LiveTrading.RunningAsync(Ledger, access, day, now, ct))
            blocker = "The paper engine is not currently running.";
        if (today != null && (today.RevokedAt != null || today.ExpiresAt <= now || account?.SessionVersion != today.SessionVersion ||
            !policy.Matches(today))) blocker = "Today's permission has ended. Check open trades at the broker.";
        return new
        {
            day.SessionDate, Selection = selected == null ? null : new { selected.AccountId, selected.Lots, selected.Version },
            Approval = today == null ? null : new { today.Version, today.ExpiresAt, today.RevokedAt },
            Blocker = blocker, History = history, policy.MaxLots,
            StopPercent = today?.StopPercent ?? policy.StopPercent, LimitOffset = today?.LimitOffset ?? policy.LimitOffset,
            TargetPercent = today?.TargetPercent ?? (account?.Broker == "sahi" ? policy.SahiTargetPercent : (decimal?)null)
        };
    }

    [HttpPut]
    public async Task<IActionResult> Select(Guid id, SelectLiveAccount request, CancellationToken ct)
    {
        var day = Day(id);
        await using var tx = await Ledger.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await Ledger.EligibleAsync(day, true, ct) || !await Ledger.Set<BrokerAccount>().AnyAsync(a =>
            a.TenantId == day.TenantId && a.OwnerId == day.OwnerId && a.Id == request.AccountId &&
            a.Market == "india" && a.BrokerUserId != null, ct))
            throw new PortfolioError(404, "Engine or verified account not found.");
        if (request.Lots <= 0 || policy.MaxLots > 0 && request.Lots > policy.MaxLots)
            throw new PortfolioError(400, "Select whole lots within the deployment cap.");
        var selected = await Selection(day, ct);
        var mine = Mine(day);
        if (selected?.Version != request.Version || await mine.AnyAsync(a => a.SessionDate == day.SessionDate ||
            Ledger.Set<ExecutionIntent>().Any(i => i.AuthorizationId == a.Id && i.Active), ct))
            throw ConflictWith("Refresh the selection. Today's authorization or unresolved trades lock changes.");
        if (selected == null)
        {
            selected = new() { TenantId = day.TenantId, OwnerId = day.OwnerId, PortfolioId = id };
            Ledger.Add(selected);
        }
        selected.AccountId = request.AccountId;
        selected.Lots = request.Lots;
        selected.Version = Guid.NewGuid();
        await Ledger.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start(Guid id, LiveCommand command, CancellationToken ct)
    {
        var day = Day(id);
        var now = clock.GetUtcNow();
        await using var tx = await Ledger.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var selected = await Selection(day, ct);
        if (selected == null || selected.Version != command.Version) throw ConflictWith("Refresh the saved selection.");
        var route = await Ledger.ConnectedAsync(day, selected.AccountId, now, ct) ?? throw ConflictWith("Broker login required.");
        if (await BlockerAsync(route, ct) is { } blocker) throw ConflictWith(blocker);
        if (route.Broker == "sahi" && command.TargetPercent != policy.SahiTargetPercent)
            throw ConflictWith("Review and confirm the current Sahi premium target.");
        var hours = FeedHours.For("india", day.SessionDate, config);
        if (selected.Lots > policy.MaxLots || now < hours.Open || now >= hours.Close.AddMinutes(-20) ||
            !await LiveTrading.RunningAsync(Ledger, access, day, now, ct) ||
            await Ledger.Set<ExecutionIntent>().AnyAsync(i => i.Broker == route.Broker && i.BrokerUserId == route.UserId && i.Active, ct) ||
            await Mine(day).AnyAsync(a => a.SessionDate == day.SessionDate, ct))
            throw ConflictWith("Engine, account or trading window unavailable. Check today's status.");
        var expires = hours.Close.AddMinutes(-20);
        await new IndiaAuthorizations(Ledger, auth, clock).ApproveAsync(User, id, day.SessionDate, selected.AccountId,
            new(route.SessionVersion, selected.Lots, policy.MaxEntries, policy.MaxDebit, policy.MaxDailyLoss,
                policy.PolicyVersion!, expires < route.ExpiresAt ? expires : route.ExpiresAt), ct,
            selected, policy.StopPercent, policy.LimitOffset, route.Broker == "sahi" ? policy.SahiTargetPercent : null);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpPost("stop")]
    public async Task<IActionResult> Stop(Guid id, LiveCommand command, CancellationToken ct)
    {
        var day = Day(id);
        var approval = await Mine(day).SingleOrDefaultAsync(a => a.SessionDate == day.SessionDate && a.Version == command.Version, ct)
            ?? throw new PortfolioError(404, "Permission not found. Refresh execution status.");
        await new IndiaAuthorizations(Ledger, auth, clock).RevokeAsync(User, id, day.SessionDate, approval.AccountId, command.Version, ct);
        return NoContent();
    }
}
