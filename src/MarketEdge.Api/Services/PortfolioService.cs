using System.Globalization;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MarketEdge.Portfolios.Worker.Execution;

namespace MarketEdge.Api.Services;

public sealed class PortfolioError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public readonly record struct PortfolioActor(Guid TenantId, Guid PrincipalId, Guid? ScheduleJobId = null,
    Guid? WatchlistRunId = null, int? NativeScheduleVersion = null)
{
    internal WorkerClaim? Worker { get; init; }
    internal string? ApplicationRole { get; init; }
    internal bool Viewer => ApplicationRole == "User";
}

public sealed partial class PortfolioService(MarketEdgeDbContext db, TimeProvider clock, IConfiguration? config = null)
{
    private IQueryable<PaperPortfolio> Owned(PortfolioActor owner) => db.Set<PaperPortfolio>()
        .Where(x => x.TenantId == owner.TenantId && x.OwnerId == owner.PrincipalId);

    private async Task<bool> DataOwnerEnabled(PaperPortfolio row, CancellationToken ct)
    {
        if (config == null || !config.GetValue<bool>("AzureAd:Enabled") && string.IsNullOrWhiteSpace(config["MarketEdge:RootAdminObjectId"])) return true;
        return await Authentication.MarketEdgeAccess.From(config).RoleAsync(db, row.TenantId, row.OwnerId, ct) == "Admin";
    }

    private IQueryable<PaperPortfolio> Readable(PortfolioActor actor) =>
        actor.ApplicationRole is "Admin" or "User"
            ? db.Set<PaperPortfolio>().Where(p => p.TenantId == actor.TenantId && p.OwnerId != Guid.Empty && !p.Archived)
            : Owned(actor);

    private static PortfolioSummary Present(PortfolioActor actor, PaperPortfolio row, PortfolioSummary summary) =>
        actor.Viewer ? summary with { Instructions = "", ModelAlias = "", MaxPositionAllocationPct = 0, CanSelectData = false }
            : summary with { CanSelectData = actor.PrincipalId == row.OwnerId };

    public async Task<PortfolioSummary[]> ListAsync(PortfolioActor owner, CancellationToken ct)
    {
        var rows = await Readable(owner).AsNoTracking().Where(x => !x.Archived)
            .OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        var result = new List<PortfolioSummary>(rows.Count);
        foreach (var row in rows) result.Add(Present(owner, row, await SummaryAsync(row, ct)));
        return result.ToArray();
    }

    public async Task<PortfolioSummary> CreateAsync(PortfolioActor owner, PortfolioCreateRequest request, CancellationToken ct)
    {
        var market = request.Market is "india" or "us" ? request.Market : throw Invalid("Choose India or US.");
        var strategy = request.Strategy ?? "long_swing";
        if (strategy is not ("long_swing" or "long_intraday" or "short_intraday" or "index_derivatives_intraday" or ScalpSession.Strategy))
            throw Invalid("Choose a supported portfolio strategy.");
        if (strategy == ScalpSession.Strategy && (owner.TenantId == Guid.Empty || owner.PrincipalId == Guid.Empty))
            throw new PortfolioError(401, "Sign in to create a scalping portfolio.");
        var pointsOnly = strategy == ScalpSession.Strategy && market == "us";
        if (pointsOnly && request.Capital != 0) throw Invalid("QQQ portfolios track points only.");
        if (!pointsOnly && (!Money(request.Capital) || request.Capital <= 0m)) throw Invalid("Opening capital must be positive.");
        var maxPositionAllocationPct = request.MaxPositionAllocationPct ?? 20;
        if (maxPositionAllocationPct is < 5 or > 20)
            throw Invalid("Maximum position allocation must be between 5% and 20%.");
        var now = clock.GetUtcNow();
        var row = new PaperPortfolio
        {
            Id = Guid.NewGuid(), OwnerId = owner.PrincipalId, TenantId = owner.TenantId,
            Name = Text(request.Name, 120, "Name"), Market = market, Currency = market == "india" ? "INR" : "USD",
            CreatedAt = now, Strategy = strategy, MaxPositionAllocationPct = maxPositionAllocationPct
        };
        // Keep the legacy non-null database column populated without exposing scheduling in MarketEdge.
        var profile = Profile(row.Id, 1, request.Instructions, request.ModelAlias ?? "Unconfigured", new TimeOnly(19, 0), now);
        db.AddRange(row, profile);
        if (!pointsOnly) Ledger(row, Guid.NewGuid(), "opening", request.Capital, null, now);
        Event(row, owner, "created", "Paper portfolio created.", now);
        await db.SaveChangesAsync(ct);
        return await SummaryAsync(row, ct);
    }

    public async Task<object> DetailAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var row = await Readable(owner).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        var positions = await Positions(row).AsNoTracking().OrderBy(x => x.Status == "open" ? 0 : 1)
            .ThenByDescending(x => x.OpenedAt).Take(500).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var verified = Openings(row, now);
        return new
        {
            Portfolio = Present(owner, row, await SummaryAsync(row, ct)),
            WatchlistPlan = await db.Set<PortfolioPlan>().AsNoTracking()
                .Where(plan => plan.PortfolioId == id && plan.Active)
                .Select(plan => new
                {
                    TargetSession = verified.Where(s => s.Date >= plan.TargetSession).Min(s => (DateOnly?)s.Date),
                    PublishedAt = plan.At
                }).SingleOrDefaultAsync(ct),
            Positions = positions,
            PositionTheses = await PositionThesesAsync(row, positions, ct),
            Watchlist = await WatchlistAsync(row, ct),
            Commands = await db.Set<PortfolioCommand>().AsNoTracking().Where(x => x.PortfolioId == id)
                .OrderBy(x => x.Status == "pending" ? 0 : 1).ThenByDescending(x => x.At).Take(100).ToListAsync(ct)
        };
    }

    public Task<PortfolioSummary> SettingsAsync(PortfolioActor owner, Guid id, PortfolioSettingsRequest request, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            Revision(row, request.Revision);
            var maxPositionAllocationPct = request.MaxPositionAllocationPct ?? row.MaxPositionAllocationPct;
            if (maxPositionAllocationPct is < 5 or > 20)
                throw Invalid("Maximum position allocation must be between 5% and 20%.");
            row.Name = Text(request.Name, 120, "Name");
            row.MaxPositionAllocationPct = maxPositionAllocationPct;
            var previous = await ReadProfileAsync(row, ct);
            var profile = Profile(id, row.ProfileVersion + 1, request.Instructions, request.ModelAlias ?? previous.ModelAlias, previous.NightlyTime, now);
            if (previous.Instructions != profile.Instructions || previous.ModelAlias != profile.ModelAlias)
            {
                row.ProfileVersion = profile.Version;
                db.Add(profile);
            }
            Event(row, owner, "settings", $"Portfolio settings updated; maximum position allocation {maxPositionAllocationPct}%.", now);
            Bump(row);
            await db.SaveChangesAsync(ct);
            return await SummaryAsync(row, ct);
        }, ct);

    public Task<PortfolioSummary> AdjustAsync(PortfolioActor owner, Guid id, PortfolioCapitalRequest request, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            if (row.Strategy == ScalpSession.Strategy)
            {
                if (row.Market == "us") throw Invalid("QQQ portfolios track points only.");
                if (await db.Set<ScalpRun>().AnyAsync(r => r.PortfolioId == id && !r.Simulation &&
                    (r.Active || r.OpenTrade || r.Unsettled > 0), ct))
                    throw Conflict("Finish the daily session and reconcile outstanding premium debits first.");
            }
            if (request.RequestId == Guid.Empty || request.Amount == 0m || !Money(request.Amount))
                throw Invalid("A non-zero capital amount and request ID are required.");
            var note = string.IsNullOrWhiteSpace(request.Note) ? null : Text(request.Note, 240, "Note");
            var original = await db.Set<PortfolioCashEntry>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.PortfolioId == id && x.RequestId == request.RequestId, ct);
            var kind = request.AdjustInitial ? "opening_adjustment" : request.Amount > 0m ? "deposit" : "withdrawal";
            if (await HasMarkReceiptAsync(id, request.RequestId, ct))
                throw Conflict("Request ID was used for a position mark.");
            if (original is not null)
            {
                if (original.Amount != request.Amount || original.Kind != kind || original.Note != note)
                    throw Conflict("Request ID was used for another capital adjustment.");
                return await SummaryAsync(row, ct);
            }
            if (request.ExpectedRevision is { } revision) Revision(row, revision);
            if (request.AdjustInitial)
            {
                if (request.ExpectedRevision is null) throw Invalid("A portfolio revision is required to edit initial capital.");
                if (await Positions(row).AnyAsync(x => x.Status == "open", ct))
                    throw Conflict("Initial capital is locked while positions are open. Use a deposit or withdrawal instead.");
                var initial = await InitialCapitalAsync(row, ct);
                if (row.Strategy == ScalpSession.Strategy && initial + request.Amount <= 0)
                    throw Invalid("Opening capital must be positive.");
                if (initial + request.Amount < 0m || !Money(initial + request.Amount))
                    throw Invalid("Initial capital must be within the supported balance and cannot be negative.");
            }
            var cash = await CashAsync(row, ct);
            // A recorded settlement may leave debt. Deposits may pay it down in installments.
            if ((request.Amount < 0m && cash + request.Amount < 0m)
                || (request.Amount > 0m && cash + request.Amount > 1_000_000_000_000m))
                throw Conflict("The adjustment would exceed available cash or the supported balance.");
            Ledger(row, request.RequestId, kind, request.Amount, note, now);
            Event(row, owner, kind, $"{request.Amount.ToString(CultureInfo.InvariantCulture)} {row.Currency}", now);
            Bump(row);
            await db.SaveChangesAsync(ct);
            return await SummaryAsync(row, ct);
        }, ct);

    public Task ArchiveAsync(PortfolioActor owner, Guid id, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            if (row.Strategy == ScalpSession.Strategy && await db.Set<ScalpRun>().AnyAsync(r =>
                r.PortfolioId == id && (r.Active || !r.Simulation && (r.OpenTrade || r.Unsettled > 0)), ct))
                throw Conflict("Finish active runs and reconcile outstanding scalping trades first.");
            if (row.Strategy == ScalpSession.Strategy && await db.Set<Authorization>().AnyAsync(a =>
                a.PortfolioId == id && (a.SelectionVersion != null && a.RevokedAt == null && a.ExpiresAt > now ||
                    db.Set<ExecutionIntent>().Any(i => i.AuthorizationId == a.Id && i.Active)), ct))
                throw Conflict("Resolve live execution before archiving this engine.");
            if (await Positions(row).AnyAsync(x => x.Status == "open", ct))
                throw Conflict("Close or void open positions before archiving.");
            row.Archived = true;
            db.Entry(row).Property<bool>(PortfolioModelConfiguration.LegacyEntryFlag).CurrentValue = false;
            Event(row, owner, "archived", "Portfolio archived.", now);
            Bump(row);
            return true;
        }, ct);

    public Task RemoveItemAsync(PortfolioActor owner, Guid id, Guid itemId, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            var item = await db.Set<PortfolioWatchItem>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.Id == itemId, ct)
                ?? throw Missing();
            if (item.Status == "removed") return true;
            if (item.Status != "active") throw Conflict("Only active watchlist items can be removed.");
            item.Status = "removed";
            Event(row, owner, "watchlist_removed", item.Ticker, now);
            Bump(row);
            return true;
        }, ct);

    public Task VoidAsync(PortfolioActor owner, Guid id, Guid positionId, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            var position = await Positions(row).SingleOrDefaultAsync(x => x.Id == positionId, ct) ?? throw Missing();
            if (position.Status == "voided") return true;
            if (position.Status != "open") throw Conflict("Only open positions can be voided.");
            position.Status = "voided";
            position.ClosedAt = now;
            await ResolveCommandsAsync(row, position.Id, "cancelled", ct);
            Ledger(row, Guid.NewGuid(), "void", position.EntryCost, position.Ticker, now);
            Event(row, owner, "position_voided", position.Ticker, now);
            Bump(row);
            return true;
        }, ct);

    public Task<PortfolioCommand> RequestCloseAsync(PortfolioActor owner, Guid id, Guid positionId, Guid requestId, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            if (requestId == Guid.Empty) throw Invalid("A request ID is required.");
            var existing = await db.Set<PortfolioCommand>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.RequestId == requestId, ct);
            if (existing is not null)
                return existing.PositionId == positionId ? existing : throw Conflict("Request ID belongs to another position.");
            var position = await Positions(row).SingleOrDefaultAsync(x => x.Id == positionId, ct) ?? throw Missing();
            if (position.Status != "open") throw Conflict("Position is not open.");
            if (position.Origin != "swing")
                throw Conflict("Use close-simulated with an explicit paper price for an agent position.");
            if (await db.Set<PortfolioCommand>().AnyAsync(x => x.PortfolioId == id && x.PositionId == positionId && x.Status == "pending", ct))
                throw Conflict("A close request is already pending.");
            var command = new PortfolioCommand
            {
                Id = Guid.NewGuid(), PortfolioId = id, PositionId = positionId, RequestId = requestId, At = now
            };
            db.Add(command);
            Event(row, owner, "close_requested", position.Ticker, now);
            Bump(row);
            return command;
        }, ct);

    public Task CancelCloseAsync(PortfolioActor owner, Guid id, Guid commandId, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            var command = await db.Set<PortfolioCommand>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.Id == commandId, ct)
                ?? throw Missing();
            if (command.Status == "cancelled") return true;
            if (command.Status != "pending") throw Conflict("Close is no longer pending.");
            command.Status = "cancelled";
            Event(row, owner, "close_cancelled", command.Id.ToString(), now);
            Bump(row);
            return true;
        }, ct);

    public Task SetGrantAsync(PortfolioActor owner, Guid id, Guid principal, PortfolioGrantRequest request, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            if (row.Strategy == ScalpSession.Strategy) throw Conflict("Scalping does not accept agent grants.");
            if (principal == Guid.Empty || (request.CanPlan && request.CanExecute))
                throw Invalid("A principal is required; legacy planning and execution grants must remain separate.");
            var existing = await db.Set<PortfolioGrant>().FindAsync([id, principal], ct);
            if (!(request.CanPlan || request.CanExecute || request.CanReadPositions || request.CanOpenPositions
                || request.CanClosePositions || request.CanUpdatePositions))
            {
                if (existing is not null) db.Remove(existing);
            }
            else
            {
                var grant = new PortfolioGrant(id, principal, request.CanPlan, request.CanExecute,
                    request.CanReadPositions, request.CanOpenPositions, request.CanClosePositions, request.CanUpdatePositions);
                if (existing is null) db.Add(grant);
                else db.Entry(existing).CurrentValues.SetValues(grant);
            }
            Event(row, owner, "agent_grant", $"{principal}: plan={request.CanPlan}, tick={request.CanExecute}, "
                + $"read positions={request.CanReadPositions}, open positions={request.CanOpenPositions}, close positions={request.CanClosePositions}.", now);
            Bump(row);
            return true;
        }, ct);

    private async Task<T> MutateAsync<T>(PortfolioActor actor, Guid id, string? capability,
        Func<PaperPortfolio, DateTimeOffset, Task<T>> action, CancellationToken ct, bool interactiveWatchlist = false)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.Set<PaperPortfolio>()
            .FromSqlInterpolated($"SELECT * FROM [portfolio].[Portfolios] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id} AND [TenantId] = {actor.TenantId}")
            .SingleOrDefaultAsync(ct) ?? throw Missing();
        // Claim and commit may share a DbContext across network I/O. Read the locked revision, not the tracked copy.
        if (actor.Worker != null || row.Strategy == ScalpSession.Strategy) await db.Entry(row).ReloadAsync(ct);
        await AuthorizeAsync(row, actor, capability, ct, interactiveWatchlist);
        if (row.Archived) throw Conflict("Portfolio is archived.");
        var result = await action(row, clock.GetUtcNow());
        if (actor.ScheduleJobId is { } job && capability is not null)
            await CheckScheduleFenceAsync(row, actor.PrincipalId, job, capability, clock.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task AuthorizeAsync(PaperPortfolio row, PortfolioActor actor, string? capability, CancellationToken ct,
        bool interactiveWatchlist = false)
    {
        if (row.TenantId != actor.TenantId) throw Missing();
        if (row.Strategy == ScalpSession.Strategy && capability != null) throw Missing();
        if (actor.Worker is { } claim)
        {
            await CheckWorkerAsync(row, actor, claim, capability, ct);
            return;
        }
        if (capability is null)
        {
            if (actor.Viewer || row.OwnerId != actor.PrincipalId &&
                (actor.ApplicationRole != "Admin" || row.OwnerId == Guid.Empty)) throw Missing();
            return;
        }
        var grants = db.Set<PortfolioGrant>().AsNoTracking().Where(x => x.PortfolioId == row.Id && x.PrincipalId == actor.PrincipalId);
        var allowed = AzureSwingBinding.For(config, row)?.Allows(actor, capability, interactiveWatchlist) == true || (capability switch
        {
            "plan" => await grants.AnyAsync(x => x.CanPlan, ct),
            "execute" => await grants.AnyAsync(x => x.CanExecute, ct),
            "openPositions" => await grants.AnyAsync(x => x.CanOpenPositions, ct),
            "updatePositions" => await grants.AnyAsync(x => x.CanUpdatePositions, ct),
            "closePositions" => await grants.AnyAsync(x => x.CanClosePositions, ct),
            _ => false
        });
        if (!allowed)
            throw Missing();
        if (actor.NativeScheduleVersion is { } nativeVersion)
        {
            if (capability != "manualPaperRun" || !await db.Set<SwingSchedule>().AsNoTracking()
                .AnyAsync(s => s.PortfolioId == row.Id && s.Enabled && s.Version == nativeVersion, ct))
                throw Conflict("Native paper schedule changed or was disabled.");
        }
        if (actor.ScheduleJobId is { } jobId)
            await CheckScheduleFenceAsync(row, actor.PrincipalId, jobId, capability, clock.GetUtcNow(), ct);
    }

    private IQueryable<PortfolioPosition> Positions(PaperPortfolio row) =>
        db.Set<PortfolioPosition>().Where(x => x.PortfolioId == row.Id);

    private IQueryable<PortfolioPosition> SwingPositions(PaperPortfolio row) =>
        Positions(row).Where(x => x.Origin == "swing");

    private Task<decimal> CashAsync(PaperPortfolio row, CancellationToken ct) =>
        db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == row.Id).SumAsync(x => x.Amount, ct);

    private Task<decimal> InitialCapitalAsync(PaperPortfolio row, CancellationToken ct) =>
        db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == row.Id
            && (x.Kind == "opening" || x.Kind == "opening_adjustment")).SumAsync(x => x.Amount, ct);

    private Task<PortfolioProfile> ReadProfileAsync(PaperPortfolio row, CancellationToken ct) =>
        db.Set<PortfolioProfile>().AsNoTracking().SingleAsync(x => x.PortfolioId == row.Id && x.Version == row.ProfileVersion, ct);

    private async Task<PortfolioSummary> SummaryAsync(PaperPortfolio row, CancellationToken ct)
    {
        var profile = await ReadProfileAsync(row, ct);
        var cash = await CashAsync(row, ct);
        var initial = await InitialCapitalAsync(row, ct);
        var contributed = initial + await db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == row.Id
            && (x.Kind == "deposit" || x.Kind == "withdrawal")).SumAsync(x => x.Amount, ct);
        var realized = await Positions(row).Where(x => x.Status == "closed").SumAsync(x => x.RealizedPnl, ct) ?? 0m;
        var open = await Positions(row).AsNoTracking().Where(x => x.Status == "open").ToListAsync(ct);
        decimal? equity = open.Any(x => x.LastPrice is null) ? null : cash + open.Sum(x => x.MarketValue!.Value);
        if (row.Strategy == ScalpSession.Strategy)
        {
            var daily = db.Set<ScalpRun>().Where(r => r.PortfolioId == row.Id && !r.Simulation);
            realized = await daily.SumAsync(r => r.Realized, ct) ?? 0;
            if (row.Market == "us" || await daily.AnyAsync(r => r.OpenTrade || r.Unsettled > 0, ct))
                equity = null;
        }
        var swingStopRisk = open.Where(x => x.Origin == "swing").Sum(x => x.OpenRiskAmount) ?? 0m;
        var agentReserve = open.Where(x => x.Origin == "agent").Sum(x => x.EntryCost);
        return new PortfolioSummary(row.Id, row.Name, row.Market, row.Currency, row.Strategy,
            row.Archived, row.Revision, CurrentPlanningPreferences(profile.Instructions), profile.ModelAlias,
            cash, contributed, equity, realized, row.LastRunAt, initial, swingStopRisk, agentReserve,
            open.Any(x => x.Origin == "agent" && x.Direction == "short"), row.MaxPositionAllocationPct);
    }

    private sealed record SelectionThesis(PortfolioEntryThesis EntryThesis, PortfolioReplacement? Replacement);

    private static SelectionThesis SelectionDetails(SwingEntryThesis thesis) =>
        new(new(thesis.Setup, thesis.Confirmation, thesis.Invalidation, thesis.PriorityRationale),
            thesis.ReplacementPositionId is { } id ? new(id, thesis.ReplacementReason!) : null);

    private async Task<Dictionary<Guid, SelectionThesis>> PositionThesesAsync(PaperPortfolio row,
        IEnumerable<PortfolioPosition> positions, CancellationToken ct)
    {
        var ids = positions.Where(p => p.Origin == "swing").Select(p => p.Id).ToArray();
        if (ids.Length == 0) return [];
        // The binding is written with the original fill, not inferred from a watchlist revision or timestamps.
        return await db.Set<SwingEntryThesis>().AsNoTracking()
            .Where(t => t.PortfolioId == row.Id && t.FilledPositionId != null && ids.Contains(t.FilledPositionId.Value))
            .ToDictionaryAsync(t => t.FilledPositionId!.Value, SelectionDetails, ct);
    }

    private async Task<object> WatchlistAsync(PaperPortfolio row, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var verified = Openings(row, now);
        return await (from item in db.Set<PortfolioWatchItem>().AsNoTracking()
               join plan in db.Set<PortfolioPlan>().AsNoTracking().Where(p => p.Active) on item.PortfolioId equals plan.PortfolioId
               join t in db.Set<SwingEntryThesis>() on new { item.PortfolioId, item.PlanId, item.Ticker, WatchItemId = item.Id }
                   equals new { t.PortfolioId, t.PlanId, t.Ticker, t.WatchItemId } into theses
               from thesis in theses.DefaultIfEmpty()
               where item.PortfolioId == row.Id && (item.PlanId == plan.Id || item.Status == "active"
                   || item.ReviewedForSession == plan.TargetSession)
               orderby item.Status == "active" descending, item.ReviewPriority ?? item.Rank,
                   item.PlanId == plan.Id descending, item.FirstSession, item.Ticker
               select new
               {
                   item.Id, item.Ticker, item.Rank, item.Confidence, item.Reason,
                   TargetSession = verified.Where(s => s.Date >= plan.TargetSession).Min(s => (DateOnly?)s.Date),
                   FirstSession = item.LastSession != null ? item.FirstSession
                       : verified.Where(s => s.Date >= item.FirstSession).Min(s => (DateOnly?)s.Date),
                   LastSession = item.LastSession ?? verified.Where(s => s.Date >= item.FirstSession)
                       .OrderBy(s => s.Date).Skip(WatchlistSessions - 1).Select(s => (DateOnly?)s.Date).FirstOrDefault(),
                   item.Status, item.Trigger, item.MaxEntry, item.Stop, item.MaxQuantity,
                   item.ReviewState, item.ReviewPriority,
                   ReviewedForSession = verified.Where(s => s.Date >= item.ReviewedForSession).Min(s => (DateOnly?)s.Date),
                   item.ReviewedAt, item.ReviewReason,
                   EntryThesis = thesis == null ? null : new PortfolioEntryThesis(thesis.Setup, thesis.Confirmation,
                       thesis.Invalidation, thesis.PriorityRationale),
                   Replacement = item.PlanId != plan.Id || thesis == null || thesis.ReplacementPositionId == null ? null :
                       new PortfolioReplacement(thesis.ReplacementPositionId.Value, thesis.ReplacementReason!)
               }).ToListAsync(ct);
    }

    private async Task ResolveCommandsAsync(PaperPortfolio row, Guid positionId, string status, CancellationToken ct)
    {
        foreach (var command in await db.Set<PortfolioCommand>().Where(x => x.PortfolioId == row.Id
            && x.PositionId == positionId && x.Status == "pending").ToListAsync(ct))
            command.Status = status;
    }

    private static PortfolioProfile Profile(Guid id, int version, string? instructions, string? alias, TimeOnly time, DateTimeOffset now)
    {
        var preferences = CurrentPlanningPreferences(instructions?.Trim() ?? "");
        if (preferences.Length > 4000) throw Invalid("Portfolio preferences must be at most 4000 characters.");
        return new PortfolioProfile(id, version, preferences, Text(alias, 120, "Model alias"), time, now);
    }

    private void Event(PaperPortfolio row, PortfolioActor actor, string kind, string detail, DateTimeOffset now) =>
        db.Add(new PortfolioActivity(Guid.NewGuid(), row.Id, actor.PrincipalId, kind, detail, now));

    private void Ledger(PaperPortfolio row, Guid request, string kind, decimal amount, string? note, DateTimeOffset now) =>
        db.Add(new PortfolioCashEntry(Guid.NewGuid(), row.Id, request, kind, amount, now, note));

    private static bool Money(decimal amount) => amount is >= -1_000_000_000_000m and <= 1_000_000_000_000m
        && decimal.Round(amount, 6) == amount;
    private static string Text(string? value, int max, string field) =>
        value?.Trim() is { Length: > 0 } text && text.Length <= max ? text : throw Invalid($"{field} must have 1–{max} characters.");
    private static void Bump(PaperPortfolio row) => row.Revision = checked(row.Revision + 1);
    private static void Revision(PaperPortfolio row, int revision)
    {
        if (row.Revision != revision) throw Conflict("Portfolio changed. Refresh and retry.");
    }
    private static PortfolioError Invalid(string message) => new(400, message);
    private static PortfolioError Missing() => new(404, "Portfolio or resource not found.");
    private static PortfolioError Conflict(string message) => new(409, message);
}
