using System.Data.Common;
using System.Text.Json;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Portfolios.Worker.Execution;

// A new daily decision, not an option fill, replay event or broker symbol.
internal sealed record IndiaSignal(IndiaDay Day, Guid Id, DateTimeOffset SignalAt,
    DateOnly Expiry, decimal Strike, string Right, int LotSize);
internal sealed record ExecutionKey(IndiaDay Day, Guid AccountId, Guid IntentId);
internal sealed record ExecutionResult(string State, ExecutionKey? Key = null);

internal sealed record EntryPlan(BrokerRoute Route, Guid SignalId, string PolicyVersion, DateTimeOffset AsOf,
    string Underlying, string Segment, string Symbol, string InstrumentId, DateOnly Expiry, decimal Strike, string Right, int LotSize,
    decimal TickSize, int MaxUnits, decimal LimitPrice, decimal MaxEntryPrice, decimal RequiredFunds,
    decimal AvailableFunds, decimal WorstCaseLoss, decimal RemainingRisk, bool NoCompetingOrders,
    bool ProtectionAndEmergencyApproved);
internal sealed record OcoPlan(DateTimeOffset AsOf, decimal LastPrice, decimal StopTrigger, decimal StopLimit,
    decimal TargetTrigger, decimal TargetLimit, MidpointRounding TriggerRounding, MidpointRounding LimitRounding);

// The policy must use account-specific master/funds/risk evidence, never paper estimates.
internal interface IExecutionPolicy
{
    EntryPlan? Entry(BrokerRoute route, Authorization approval, IndiaSignal signal);
    OcoPlan? Protection(BrokerRoute route, string policyVersion, ExecutionIntent position, int units, decimal average);
    decimal? ExitLimit(BrokerRoute route, string policyVersion, ExecutionIntent position, int units);
}

internal sealed partial class IndiaExecution
{
    private readonly IDbContextFactory<ExecutionLedger> _factory;
    private readonly TimeProvider _clock;
    private readonly IExecutionTransport _transport;
    private readonly IExecutionPolicy? _policy;
    private static readonly Dictionary<string, Func<BrokerGateway, IndiaBroker>> Brokers = new()
    {
        ["sahi"] = gateway => new SahiBroker(gateway),
        ["zerodha"] = gateway => new KiteBroker(gateway)
    };

    // Default construction is always non-trading.
    public IndiaExecution(IDbContextFactory<ExecutionLedger> factory, TimeProvider clock)
        : this(factory, clock, new DisabledExecutionTransport(), null) { }

    internal IndiaExecution(IDbContextFactory<ExecutionLedger> factory, TimeProvider clock,
        IExecutionTransport transport, IExecutionPolicy? policy) =>
        (_factory, _clock, _transport, _policy) = (factory, clock, transport, policy);

    public async Task<ExecutionResult[]> OnDailySignalAsync(IndiaSignal signal, CancellationToken ct)
    {
        if (_policy is null) return [new("Disabled")];
        var now = _clock.GetUtcNow();
        if (signal.Id == Guid.Empty || signal.Day.SessionDate != IndiaDay.Date(now) ||
            IndiaDay.Date(signal.SignalAt) != signal.Day.SessionDate || signal.SignalAt > now ||
            now - signal.SignalAt > TimeSpan.FromSeconds(30) || signal.Right is not ("CE" or "PE") ||
            signal.LotSize <= 0 || signal.Expiry < signal.Day.SessionDate || signal.Strike <= 0) return [];
        await using var db = await _factory.CreateDbContextAsync(ct);
        if (!await db.EligibleAsync(signal.Day, true, ct)) return [];
        var approvals = await db.Approved(signal.Day).AsNoTracking().Where(a =>
            a.ApprovedAt < signal.SignalAt && a.RevokedAt == null && a.ExpiresAt > now).ToArrayAsync(ct);
        return await Task.WhenAll(approvals.Select(a => RunAsync(a, signal, null, false, ct)));
    }

    // Discovery is independent of today's approvals, settings and auto-start.
    public async Task<ExecutionKey[]> OutstandingAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await (from i in db.Set<ExecutionIntent>() join a in db.Set<Authorization>() on i.AuthorizationId equals a.Id
                      where i.Active
                      select new ExecutionKey(new IndiaDay(a.TenantId, a.OwnerId, a.PortfolioId, a.SessionDate),
                          a.AccountId, i.Id)).ToArrayAsync(ct);
    }

    public async Task<ExecutionResult> ReconcileAsync(ExecutionKey key, bool requestExit, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var approval = await db.Approved(key.Day).AsNoTracking().SingleOrDefaultAsync(a => a.AccountId == key.AccountId, ct);
        return approval is null ? new("Unavailable") : await RunAsync(approval, null, key, requestExit, ct);
    }

    internal async Task<ExecutionResult> RunAsync(Authorization approval, IndiaSignal? signal,
        ExecutionKey? key, bool requestExit, CancellationToken ct)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(ct);
            var flow = new AccountFlow(this, db, approval, ct);
            return await flow.RunAsync(signal, key, requestExit);
        }
        catch (DbUpdateException) { return new("LedgerConflict", key); }
        catch (DbException) { return new("LedgerUnavailable", key); }
        catch (Exception ex) when (Failure(ex, ct)) { return new("ReconciliationRequired", key); }
    }

    private static bool Failure(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is InvalidOperationException or HttpRequestException or TimeoutException or OperationCanceledException or
            IOException or InvalidDataException or KeyNotFoundException or JsonException or FormatException or
            OverflowException or ArgumentException or NotSupportedException or PortfolioError or UnauthorizedAccessException or KiteCandleException;

    private sealed partial class AccountFlow(IndiaExecution execution, ExecutionLedger db,
        Authorization approval, CancellationToken ct)
    {
        private DateTimeOffset Now => execution._clock.GetUtcNow();
        private BrokerRoute _route = null!;
        private IndiaBroker _broker = null!;
        private ExecutionIntent _intent = null!;
        private ExecutionKey Key => new(approval.Day, approval.AccountId, _intent.Id);

        private async Task<ExecutionResult> SaveAsync(string state, bool release = false)
        {
            _intent.State = state;
            _intent.UpdatedAt = Now;
            _intent.Active = !release;
            ++_intent.Revision;
            await db.SaveChangesAsync(ct);
            return new(state, Key);
        }

        private bool Fresh(DateTimeOffset at) => at <= Now && Now - at <= TimeSpan.FromSeconds(3);

        private async Task<bool> CurrentAsync(bool entry, IndiaSignal? signal, EntryPlan? plan, CancellationToken token)
        {
            var now = Now;
            if (!await db.EligibleAsync(approval.Day, entry, token) ||
                await db.ConnectedAsync(approval.Day, approval.AccountId, now, token) != _route) return false;
            if (!entry) return true;
            if (execution._transport is ILiveStop live && !await live.CurrentAsync(db, token)) return false;
            return signal is not null && plan is not null && approval.SessionVersion == _route.SessionVersion &&
                IndiaDay.Date(now) == approval.SessionDate && now - signal.SignalAt <= TimeSpan.FromSeconds(30) &&
                approval.ApprovedAt < signal.SignalAt && signal.SignalAt <= now && Fresh(plan.AsOf) &&
                await db.InSessionAsync(approval.Day, now, approval.ExpiresAt, token) &&
                await db.Approved(approval.Day).AsNoTracking().AnyAsync(a => a.Id == approval.Id &&
                    a.Version == approval.Version && a.RevokedAt == null && a.ExpiresAt > now &&
                    a.Broker == _route.Broker && a.BrokerUserId == _route.UserId && a.AccountId == _route.AccountId, token)
                && await WithinRiskAsync(plan) && execution._policy?.Entry(_route, approval, signal) == plan;
        }

        internal async Task<ExecutionResult> RunAsync(IndiaSignal? signal, ExecutionKey? key, bool requestExit)
        {
            if (key is not null)
            {
                var position = await db.Set<ExecutionIntent>().Include(i => i.Protection)
                    .Include(i => i.Orders).ThenInclude(o => o.Fills)
                    .SingleOrDefaultAsync(i => i.Id == key.IntentId && i.AuthorizationId == approval.Id &&
                        i.Broker == approval.Broker && i.BrokerUserId == approval.BrokerUserId && i.Active, ct);
                if (position is null) return new("Unavailable");
                _intent = position;
            }
            var route = await db.ConnectedAsync(approval.Day, approval.AccountId, Now, ct);
            if (route is null || route.UserId != approval.BrokerUserId || route.Broker != approval.Broker ||
                !Brokers.TryGetValue(route.Broker, out var create))
                return key is null ? new("Unavailable") : await SaveAsync("AccountRecoveryRequired");
            _route = route;
            EntryPlan? plan = null;
            var gateway = new BrokerGateway(execution._transport, route,
                (entry, token) => CurrentAsync(entry, signal, plan, token));
            _broker = create(gateway);
            if (signal is not null)
            {
                if (!_broker.SupportsProtection) return new("UnsupportedProtection");
                if (_broker is SahiBroker && (approval.SelectionVersion == null || approval.TargetPercent is not > 0))
                    return new("UnsupportedProtection");
                if (route.SessionVersion != approval.SessionVersion) return new("SessionChanged");
                plan = execution._policy?.Entry(route, approval, signal);
                if (plan is null || !await PreflightAsync(signal, plan)) return new("Blocked");
                _intent = new ExecutionIntent
                {
                    AuthorizationId = approval.Id, AuthorizationVersion = approval.Version,
                    Broker = route.Broker, BrokerUserId = route.UserId, SignalId = signal.Id, SignalAt = signal.SignalAt,
                    Symbol = plan.Symbol, InstrumentId = plan.InstrumentId, Expiry = plan.Expiry, Strike = plan.Strike,
                    Right = plan.Right, LotSize = plan.LotSize, TickSize = plan.TickSize, Units = checked(plan.LotSize * approval.Lots)
                };
                db.Add(_intent);
                await SaveAsync("Reserved");
            }
            try
            {
                if (plan is not null)
                {
                    if (!await gateway.PermittedAsync(true, true, ct) || await _broker.NetAsync(plan.Symbol, ct) != 0 ||
                        !await CurrentAsync(true, signal, plan, ct))
                        return await SaveAsync("Blocked", true);
                    await SubmitAsync("Entry", _intent.Units, plan.LimitPrice);
                }
                if (_intent.Orders.Count == 0) return await SaveAsync("Blocked", true);
                return await ReconcileAsync(requestExit);
            }
            catch (Exception ex) when (Failure(ex, ct))
            {
                return await SaveAsync("ReconciliationRequired");
            }
        }

        private async Task<bool> PreflightAsync(IndiaSignal signal, EntryPlan plan)
        {
            var units = checked(approval.Lots * signal.LotSize);
            if (plan.Route != _route || plan.SignalId != signal.Id || plan.PolicyVersion != approval.PolicyVersion ||
                !plan.ProtectionAndEmergencyApproved || !plan.NoCompetingOrders || !Fresh(plan.AsOf) ||
                plan.Underlying != "NIFTY" || plan.Segment != "NFO" || string.IsNullOrWhiteSpace(plan.Symbol) ||
                string.IsNullOrWhiteSpace(plan.InstrumentId) ||
                plan.Expiry != signal.Expiry || plan.Strike != signal.Strike || plan.Right != signal.Right ||
                plan.LotSize != signal.LotSize || units <= 0 || units > plan.MaxUnits || plan.TickSize <= 0 ||
                plan.LimitPrice <= 0 || plan.LimitPrice > plan.MaxEntryPrice || plan.LimitPrice % plan.TickSize != 0 ||
                plan.RequiredFunds < units * plan.LimitPrice || plan.RequiredFunds > approval.MaxDebit ||
                plan.RequiredFunds > plan.AvailableFunds || plan.WorstCaseLoss <= 0 ||
                plan.WorstCaseLoss > plan.RemainingRisk) return false;
            var intents = db.Set<ExecutionIntent>().AsNoTracking();
            if (await intents.AnyAsync(i => i.AuthorizationId == approval.Id && i.SignalId == signal.Id ||
                i.Active && i.Broker == approval.Broker && i.BrokerUserId == approval.BrokerUserId, ct)) return false;
            return await WithinRiskAsync(plan);
        }

        private async Task<bool> WithinRiskAsync(EntryPlan plan)
        {
            var closed = await db.Set<ExecutionIntent>().Where(i => i.AuthorizationId == approval.Id && i.State == "Flat")
                .Select(i => i.GrossInr).ToArrayAsync(ct);
            return closed.Length < approval.MaxEntries && closed.All(p => p.HasValue) &&
                plan.WorstCaseLoss <= approval.MaxDailyLoss + Math.Min(0, closed.Sum() ?? 0);
        }

        private async Task SubmitAsync(string leg, int units, decimal price)
        {
            var order = new ExecutionOrder
            {
                IntentId = _intent.Id, Leg = leg, Units = units, LimitPrice = price, CreatedAt = Now
            };
            _intent.Orders.Add(order);
            await SaveAsync(leg + "Submitting");
            var ids = await _broker.PlaceAsync(_intent.Symbol, order, ct);
            order.BrokerOrderId = ids.Single();
            order.Status = "Acknowledged";
            await SaveAsync(leg + "Acknowledged");
        }
    }
}
