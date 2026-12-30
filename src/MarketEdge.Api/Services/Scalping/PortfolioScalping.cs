using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private static void RequireScalp(PaperPortfolio row)
    {
        if (row.Strategy != ScalpSession.Strategy || row.OwnerId == Guid.Empty || row.TenantId == Guid.Empty)
            throw Missing();
    }

    private async Task<PaperPortfolio> ScalpBook(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var row = await Readable(owner).AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) ?? throw Missing();
        RequireScalp(row);
        return row;
    }

    private static int Budget(decimal amount) => amount > 0 && amount <= int.MaxValue / 1_000_000m &&
        decimal.Round(amount, 6) == amount ? (int)(amount * 1_000_000m) :
        throw Invalid("Enter a positive review cap in USD, up to 2147.483647 with at most six decimal places.");

    private async Task<PortfolioModel> ScalpModel(Guid tenant, Guid? id, int version, CancellationToken ct)
    {
        var m = await db.Set<PortfolioModel>().AsNoTracking().SingleOrDefaultAsync(m => m.TenantId == tenant
            && m.Id == id && m.Version == version && m.Enabled && m.ProtectedKey != "", ct);
        if (m == null || !PortfolioFoundryEndpoint.SupportedModel(m.BaseModel ?? m.Deployment))
            throw Conflict("Review model unavailable or changed. Choose an enabled model.");
        return m;
    }

    private async Task ValidateScalpFeed(PaperPortfolio row, Guid? account, DateTimeOffset now, CancellationToken ct)
    {
        if (row.Market == "us")
        {
            if (account.HasValue) throw Invalid("QQQ uses no broker.");
            if (!ScalpFeed.QqqEnabled(config)) throw Conflict("Enable Alpaca market data or Yahoo paper prices for QQQ.");
        }
        else if (!await db.BrokerAccounts.AnyAsync(b => b.Id == account && b.TenantId == row.TenantId &&
            b.OwnerId == row.OwnerId && b.Market == "india" && b.Status == "connected" && b.ExpiresAt > now, ct))
            throw Conflict("Select a connected India read account in Broker Login.");
    }

    public async Task<ScalpDashboard> ConfigureScalpingAsync(PortfolioActor owner, Guid id, ScalpSettings request, CancellationToken ct)
    {
        await MutateAsync(owner, id, null, async (row, now) =>
        {
            RequireScalp(row);
            var a = await db.Set<PortfolioAutomation>().FindAsync([id], ct) ?? Defaults(row);
            if (owner.PrincipalId != row.OwnerId)
            {
                if (request.AccountId.HasValue) throw new PortfolioError(403, "Only the data owner may choose a read account.");
                request = request with { AccountId = a.AccountId };
            }
            if (a.Version != request.Version || row.TenantId != a.TenantId) throw Conflict("Refresh the portfolio settings.");
            if (request.Lots < 1 || row.Market == "us" && request.Lots != 1) throw Invalid("Choose a positive whole lot count for India only.");
            var settings = await db.Set<ScalpConfiguration>().FindAsync([id], ct) ?? new ScalpConfiguration { PortfolioId = id };
            var budget = Budget(request.BudgetUsd);
            if (await db.Set<ScalpRun>().AnyAsync(r => r.PortfolioId == id && !r.Simulation && r.Active, ct)
                && (request.AccountId != a.AccountId || request.Lots != settings.Lots || request.ModelId != a.ModelId ||
                    request.ModelVersion != settings.ModelVersion || budget != a.BudgetMicroUsd))
                throw Conflict("Account, lots, budget and model are pinned for the current trading day.");
            await ScalpModel(row.TenantId, request.ModelId, request.ModelVersion, ct);
            await ValidateScalpFeed(row, request.AccountId, now, ct);
            if (a.Version == 0) db.AddRange(a, settings);
            settings.Lots = request.Lots;
            settings.ModelVersion = request.ModelVersion;
            settings.Problem = null;
            a.ModelId = request.ModelId;
            a.AccountId = request.AccountId;
            a.AutoStart = request.AutoStart;
            a.NightlyEnabled = false;
            a.BudgetMicroUsd = budget;
            a.Version++;
            await SaveTopicsAsync(row, request.DestinationIds, ct);
            Event(row, owner, "scalp_settings", "Updated intraday paper trading settings.", now);
            Bump(row);
            return true;
        }, ct);
        return await ScalpingAsync(owner, id, ct);
    }

    private static DateTimeOffset? DailyStop(string market, DateOnly day, DateTimeOffset? requested) =>
        requested is { } at && ExchangeDay(market, at) == day ? at : null;

    private static string? RestartBlocker(ScalpRun run, ScalpSession state, DateTimeOffset now)
    {
        if (run.Simulation || run.Active || run.Status != "stopped" || run.OpenTrade || run.Unsettled != 0)
            return "Only a fully stopped daily session with no outstanding positions can restart.";
        if (run.Spent >= run.DailyBudget) return "Today's review budget has been used.";
        return state.RestartBlocker(now);
    }

    private async Task<ScalpSession> ValidateRestart(PaperPortfolio book, ScalpRun run, PortfolioAutomation automation,
        ScalpConfiguration settings, DateTimeOffset now, CancellationToken ct)
    {
        var state = ScalpSession.Read(run.State);
        if (RestartBlocker(run, state, now) is { } reason) throw Conflict(reason);
        if (run.AccountId != automation.AccountId || run.ModelId != automation.ModelId ||
            run.ModelVersion != settings.ModelVersion || run.Lots != settings.Lots || run.DailyBudget != automation.BudgetMicroUsd)
            throw Conflict("Restore today's original account, model, lots and review budget before restarting.");
        if (state.Open != default && book.Market == "india" && state.Cash != await CashAsync(book, ct))
            throw Conflict("Paper cash changed after the stop. Cannot resume today's ledger.");
        return state;
    }

    public async Task<ScalpDashboard> ScalpControlAsync(PortfolioActor owner, Guid id, int version, ScalpControl action, CancellationToken ct)
    {
        await MutateAsync(owner, id, null, async (row, now) =>
        {
            RequireScalp(row);
            var a = await db.Set<PortfolioAutomation>().FindAsync([id], ct) ?? throw Conflict("Save scalping settings first.");
            var settings = await db.Set<ScalpConfiguration>().FindAsync([id], ct) ?? throw Missing();
            if (a.Version != version || row.TenantId != a.TenantId) throw Conflict("Scalping settings changed. Refresh first.");
            var day = ExchangeDay(row.Market, now);
            var stop = DailyStop(row.Market, day, settings.StopRequestedAt);
            var run = await db.Set<ScalpRun>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.PortfolioId == id && !r.Simulation && r.Session == day, ct);
            var cancelRestart = action == ScalpControl.Stop && run?.Status == "stopped" &&
                a.Session == day && a.StartedAt != null;
            if (action == ScalpControl.Restart)
            {
                if (stop == null || a.Session != day || a.StartedAt != null)
                    throw Conflict("No stopped session to restart today.");
                // A stop before the worker's first claim has no run to resume.
                if (run != null) await ValidateRestart(row, run, a, settings, now, ct);
            }
            else if (stop != null || run is { Active: false } && !cancelRestart)
                throw Conflict("Today's session is stopping or closed. Only an eligible owner stop can be restarted.");
            if (action is ScalpControl.Start or ScalpControl.Restart)
            {
                await ValidateScalpFeed(row, a.AccountId, now, ct);
                await ScalpModel(row.TenantId, a.ModelId, settings.ModelVersion, ct);
                var hours = FeedHours.For(row.Market, day, config);
                if (now < hours.Open || now >= hours.Close.AddMinutes(-20))
                    throw Conflict("Outside the trading session or the session is already closed.");
                if (action == ScalpControl.Restart)
                {
                    settings.StopRequestedAt = null;
                    settings.Problem = null;
                }
            }
            if (action == ScalpControl.Stop)
            {
                if (run?.Active != true && (a.Session != day || a.StartedAt == null))
                    throw Conflict("No daily session to stop.");
                settings.StopRequestedAt = now;
            }
            a.Session = day;
            a.StartedAt = action is ScalpControl.Start or ScalpControl.Restart ? now : null;
            a.Version++;
            var (kind, detail) = action switch
            {
                ScalpControl.Start => ("scalp_start", "Requested a start after feed verification."),
                ScalpControl.Pause => ("scalp_pause", "Paused entries. Exit monitoring continues."),
                ScalpControl.Stop => ("scalp_stop", "Requested closure of any open paper position and an end to today's monitoring."),
                ScalpControl.Restart => ("scalp_restart", "Requested a restart with today's trades, limits and review spending intact."),
                _ => throw Invalid("Unknown scalping action.")
            };
            Event(row, owner, kind, detail, now);
            Bump(row);
            return true;
        }, ct);
        return await ScalpingAsync(owner, id, ct);
    }

    public async Task<ScalpDashboard> ScalpingAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var row = await ScalpBook(owner, id, ct);
        var now = clock.GetUtcNow();
        var s = await db.Set<ScalpConfiguration>().AsNoTracking().SingleOrDefaultAsync(s => s.PortfolioId == id, ct);
        var a = await db.Set<PortfolioAutomation>().AsNoTracking().SingleOrDefaultAsync(a =>
            a.TenantId == owner.TenantId && a.PortfolioId == id, ct);
        var topics = await db.Set<PortfolioSubscription>().Where(x => x.PortfolioId == id && x.TenantId == owner.TenantId)
            .Select(x => x.DestinationId).ToArrayAsync(ct);
        var account = row.Market == "us" || owner.Viewer || owner.PrincipalId != row.OwnerId ? null : await db.BrokerAccounts.AsNoTracking().Where(b => b.TenantId == owner.TenantId
            && b.OwnerId == owner.PrincipalId && b.IsDataDefault && b.Status == "connected" && b.ExpiresAt > now)
            .Select(b => b.Label).SingleOrDefaultAsync(ct);
        var settings = !owner.Viewer && s != null && a?.ModelId is Guid model ? new ScalpSettings(a.Version, owner.PrincipalId == row.OwnerId ? a.AccountId : null, s.Lots, model,
            s.ModelVersion, a.BudgetMicroUsd / 1_000_000m, a.AutoStart, topics) : null;
        var day = ExchangeDay(row.Market, now);
        var stop = DailyStop(row.Market, day, s?.StopRequestedAt);
        var started = stop == null && a?.Session == day && a.StartedAt.HasValue;
        var runs = await ScalpViews(id, false, null, ct, owner.Viewer, stop != null ? day : null, started ? day : null);
        var today = runs.FirstOrDefault(r => r.Run.Date == day);
        var running = started && today?.Run.Status is not ("completed" or "failed" or "locked" or "stopping" or "stopped" or "restarting");
        return new(settings, running, s?.Heartbeat >= now.AddMinutes(-2), owner.Viewer ? null : s?.Problem ?? today?.Run.Error,
            account, today ?? runs.FirstOrDefault(), runs.Select(r => r.Run).ToArray(), stop);
    }

    public async Task<ScalpRunSummary[]> SimulationsAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var book = await ScalpBook(owner, id, ct);
        return (await ScalpViews(id, true, null, ct, owner.Viewer, hideSource: book.OwnerId != owner.PrincipalId))
            .Select(x => x.Run).ToArray();
    }

    public async Task<ScalpRunView> ScalpRunAsync(PortfolioActor owner, Guid id, Guid runId, bool simulation, CancellationToken ct)
    {
        var book = await ScalpBook(owner, id, ct);
        return (await ScalpViews(id, simulation, runId, ct, owner.Viewer, hideSource: book.OwnerId != owner.PrincipalId))
            .SingleOrDefault() ?? throw Missing();
    }

    private async Task<ScalpRunView[]> ScalpViews(Guid id, bool simulation, Guid? runId, CancellationToken ct, bool viewer,
        DateOnly? stoppingDay = null, DateOnly? restartingDay = null, bool hideSource = false)
    {
        var query = db.Set<ScalpRun>().AsNoTracking().Where(r => r.PortfolioId == id && r.Simulation == simulation);
        if (runId.HasValue) query = query.Where(r => r.Id == runId);
        var runs = await query.OrderByDescending(r => r.Sequence).Take(simulation ? 10 : 30).ToArrayAsync(ct);
        if (runs.Length == 0) return [];
        var ids = runs.Select(r => r.Id).ToArray();
        var parts = await (from m in db.Set<ScalpMessage>() join p in db.Set<PortfolioNotificationPart>() on m.EventId equals p.EventId
                           join d in db.Set<PortfolioDestination>() on p.DestinationId equals d.Id
                           where ids.Contains(m.RunId) && p.PortfolioId == id
                           select new { m.RunId, p.Status, p.DestinationId, p.ThreadId,
                               Topic = d.Version == p.DestinationVersion ? d.Name : "Previous topic" }).ToListAsync(ct);
        return runs.Select(r =>
        {
            var state = ScalpSession.Read(r.State);
            var delivery = parts.Where(x => x.RunId == r.Id).ToArray();
            var sent = delivery.Count(x => x.Status == "sent");
            var pending = delivery.Count(x => x.Status is "pending" or "sending");
            var status = r.Active && r.Session == stoppingDay ? "stopping" :
                r.Status == "stopped" && r.Session == restartingDay ? "restarting" : r.Status;
            var summary = new ScalpRunSummary(r.Id, r.Session, r.CreatedAt, status, r.ModelName, r.Source, r.Error,
                state.Bars.Count, r.Points, state.Gross, state.Net, state.Entries, state.Priced,
                r.Unsettled, r.Spent / 1_000_000m, r.Bindings != "[]" || delivery.Length > 0, sent, pending, delivery.Length - sent - pending,
                status == "stopped" ? RestartBlocker(r, state, clock.GetUtcNow()) : null);
            var topics = delivery.GroupBy(x => new { x.DestinationId, x.Topic, x.ThreadId }).Select(g =>
                new ScalpDelivery(g.Key.Topic, g.Key.ThreadId, g.Count(x => x.Status == "sent"),
                    g.Count(x => x.Status is "pending" or "sending"),
                    g.Count(x => x.Status is "failed" or "uncertain" or "canceled"))).ToArray();
            var timeline = state.Timeline(simulation && runId.HasValue);
            if (hideSource && simulation) summary = summary with { Source = "Simulation" };
            if (viewer)
            {
                summary = summary with { Model = "", Source = simulation ? "Simulation" : "Paper session", Error = null, SpentUsd = 0, SendTelegram = false,
                    Sent = 0, Pending = 0, Failed = 0, RestartBlocker = null };
                topics = [];
                timeline.Events = timeline.Events.Select(e => e with { Message = null,
                    Detail = e.Kind is "alert" or "review" ? e.Decision ?? e.Kind : e.Detail }).ToArray();
            }
            return new ScalpRunView(summary, [.. state.Bars], timeline.Events, state.Cash, state.Loss, state.Profit,
                topics, timeline.Scans, timeline.Reconstructed);
        }).ToArray();
    }

    private static ScalpRun NewRun(PortfolioAutomation a, ScalpConfiguration s, PortfolioModel model,
        DateOnly day, DateTimeOffset now) => new()
    {
        PortfolioId = a.PortfolioId, Session = day, CreatedAt = now, Lots = s.Lots,
        SettingsVersion = a.Version, ModelId = model.Id, ModelVersion = model.Version, ModelName = model.Name,
        InputRate = model.InputRate, OutputRate = model.OutputRate, Deployment = model.Deployment,
        DailyBudget = a.BudgetMicroUsd, Budget = a.BudgetMicroUsd
    };

    public Task<Guid> SimulateAsync(PortfolioActor owner, Guid id, SimulationRequest request, CancellationToken ct) =>
        MutateAsync(owner, id, null, async (row, now) =>
        {
            RequireScalp(row);
            if (request.RequestId == Guid.Empty) throw Invalid("Simulation request ID required.");
            if (owner.PrincipalId != row.OwnerId && row.Market == "india" &&
                !await db.Set<ScalpRun>().AnyAsync(r => r.PortfolioId == id && !r.Simulation && r.Session == request.Date &&
                    (r.Status == "completed" || r.Status == "stopped") && db.Set<ScalpTape>().Any(t => t.RunId == r.Id), ct))
                throw Conflict("Only the data owner can simulate an unrecorded India session.");
            var digest = Digest(JsonSerializer.Serialize(request));
            var receipt = await db.Set<ScalpRequest>().FindAsync([id, request.RequestId], ct);
            if (receipt != null) return receipt.Digest == digest ? receipt.RunId : throw Conflict("Request ID already used.");
            var s = await db.Set<ScalpConfiguration>().FindAsync([id], ct) ?? throw Conflict("Save the portfolio settings first.");
            var a = await db.Set<PortfolioAutomation>().FindAsync([id], ct) ?? throw Missing();
            if (a.Version != request.Version || a.TenantId != owner.TenantId) throw Conflict("Refresh the portfolio settings.");
            if (request.Date == default || request.Date > ExchangeDay(row.Market, now) ||
                FeedHours.For(row.Market, request.Date, config).Close > now)
                throw Invalid("Choose a completed trading day.");
            var model = await ScalpModel(row.TenantId, request.ModelId, request.ModelVersion, ct);
            var run = NewRun(a, s, model, request.Date, now);
            run.Simulation = true;
            run.Budget = request.BudgetUsd.HasValue ? Budget(request.BudgetUsd.Value) : 0;
            if (request.SendTelegram)
            {
                var routes = await ScalpBindings(row, ct);
                if (routes.Length == 0 || routes.Length != await db.Set<PortfolioSubscription>().CountAsync(x => x.PortfolioId == id, ct)
                    || request.Topics?.Length != routes.Length || !routes.All(r =>
                        request.Topics.Contains(new SimulationTopic(r.DestinationId, r.DestinationVersion, r.BotVersion))))
                    throw Conflict("Verify and save daily Telegram topics before opting in.");
                run.Bindings = JsonSerializer.Serialize(routes);
            }
            var history = db.Set<ScalpRun>().Where(r => r.PortfolioId == id && r.Simulation);
            if (await history.AnyAsync(r => r.Active, ct)) throw Conflict("A simulation is already running.");
            var expired = await history.OrderByDescending(r => r.Sequence).Skip(9).Select(r => r.Id).ToArrayAsync(ct);
            if (expired.Length > 0)
            {
                await db.Set<ScalpTape>().Where(x => expired.Contains(x.RunId)).ExecuteDeleteAsync(ct);
                await history.Where(r => expired.Contains(r.Id)).ExecuteDeleteAsync(ct);
            }
            db.AddRange(run, new ScalpRequest(id, request.RequestId, digest, run.Id));
            return run.Id;
        }, ct);
}
