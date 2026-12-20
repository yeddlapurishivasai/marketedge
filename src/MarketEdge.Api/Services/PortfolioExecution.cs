using System.Globalization;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private static readonly TimeSpan FinalCandleGrace = TimeSpan.FromMinutes(5);

    internal static IQueryable<PortfolioExchangeSession> TradingSessions(MarketEdgeDbContext db, DateTimeOffset now) =>
        db.Set<PortfolioExchangeSession>().AsNoTracking().Where(s => s.VerifiedAt <= now && s.Open.AddMinutes(5) <= now);

    private IQueryable<PortfolioExchangeSession> Openings(PaperPortfolio row, DateTimeOffset now) =>
        TradingSessions(db, now).Where(x => x.Market == row.Market);

    private IQueryable<PortfolioPlan> SessionPlans(PaperPortfolio row, PortfolioExchangeSession session, DateTimeOffset now)
    {
        var days = Openings(row, now);
        return db.Set<PortfolioPlan>().Where(p => p.PortfolioId == row.Id && p.Active
            && p.ProfileVersion == row.ProfileVersion && p.At <= now && p.TargetSession <= session.Date
            && (p.TargetSession == session.Date || p.At < session.Open
                && !days.Any(d => d.Date >= p.TargetSession && d.Date < session.Date)));
    }

    private Task<PortfolioExchangeSession?> OpenSessionAsync(PaperPortfolio row, DateTimeOffset now, CancellationToken ct) =>
        Openings(row, now).SingleOrDefaultAsync(x => now < x.Close, ct);

    private Task<PortfolioExchangeSession?> PaperEvaluationSessionAsync(
        PaperPortfolio row, DateTimeOffset now, CancellationToken ct) =>
        Openings(row, now).SingleOrDefaultAsync(x => now < x.Close.AddMinutes(5), ct);

    private static void RequireLegacyMonitorStrategy(PaperPortfolio row)
    {
        if (row.Strategy != "long_swing") throw Conflict("The legacy monitor supports only Long Swing portfolios.");
    }

    public async Task<object> AgentStateAsync(PortfolioActor actor, Guid id, CancellationToken ct)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "execute", ct);
        if (row.Archived) throw Missing();
        RequireLegacyMonitorStrategy(row);
        var now = clock.GetUtcNow();
        var session = await OpenSessionAsync(row, now, ct);
        var window = session is null ? (DateTimeOffset?)null : CurrentWindow(session, now);
        var receipt = window is null ? null : await db.Set<PortfolioTick>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.PortfolioId == id && x.Session == session!.Date && x.WindowStart == window, ct);
        var regime = await ResolveRegimeAsync(row, session, now, ct);
        return new
        {
            Portfolio = await SummaryAsync(row, ct),
            Positions = await SwingPositions(row).AsNoTracking().Where(x => x.Status == "open").OrderBy(x => x.Ticker).ToListAsync(ct),
            Watchlist = await WatchlistAsync(row, ct),
            Commands = await db.Set<PortfolioCommand>().AsNoTracking().Where(x => x.PortfolioId == id && x.Status == "pending"
                && db.Set<PortfolioPosition>().Any(p => p.PortfolioId == id && p.Id == x.PositionId && p.Origin == "swing"))
                .OrderBy(x => x.At).Take(100).ToListAsync(ct),
            Session = session is null ? null : new { session.Date, session.Open, session.Close },
            CurrentRun = receipt is null ? null : Replay(receipt),
            Regime = regime.Label,
            RegimeCurrentForSession = regime.Verified,
            row.Revision
        };
    }

    private async Task<(string Label, bool Verified)> ResolveRegimeAsync(
        PaperPortfolio row, PortfolioExchangeSession? session, DateTimeOffset now, CancellationToken ct)
    {
        if (session is null) return ("unavailable", false);
        var prior = await Openings(row, now).Where(x => x.Date < session.Date)
            .OrderByDescending(x => x.Date).Select(x => (DateOnly?)x.Date).FirstOrDefaultAsync(ct);
        if (prior is null) return ("unavailable", false);
        var data = row.Market == "india"
            ? await LatestRegimeAsync(db.IndianRegimeSnapshots.AsNoTracking(), session.Date, ct)
            : await LatestRegimeAsync(db.USRegimeSnapshots.AsNoTracking(), session.Date, ct);
        if (data is null) return ("unavailable", false);
        var created = Utc(data.CreatedAt);
        var current = data.Available && data.ConditionAvailable && data.BreadthAvailable
            && data.BreadthAsOfDate == prior && created <= now
            && (data.IsIntraday
                ? data.AsOfDate == session.Date && data.ConditionAsOfDate == session.Date && created >= session.Open
                    && now - created <= TimeSpan.FromMinutes(45)
                : data.AsOfDate == prior && data.ConditionAsOfDate == prior);
        return (data.Regime switch
        {
            "RiskOn" => "risk_on", "SelectiveRiskOn" => "selective_risk_on", "Caution" => "caution",
            "RiskOff" => "risk_off", "Mixed" => "mixed", _ => "unavailable"
        }, current);
    }

    private static async Task<RegimeSnapshotBase?> LatestRegimeAsync<T>(IQueryable<T> rows, DateOnly through, CancellationToken ct)
        where T : RegimeSnapshotBase =>
        await rows.Where(x => x.AsOfDate <= through).OrderByDescending(x => x.AsOfDate).FirstOrDefaultAsync(ct);

    public Task<object> ExecuteTickAsync(PortfolioActor actor, Guid id, PortfolioTickRequest request,
        bool allowYahooFills, SwingPortfolioContextService source, CancellationToken ct) =>
        ExecuteTickCoreAsync(actor, id, request, allowYahooFills, source, ct, ownerCommand: false);

    private Task<object> ExecuteTickCoreAsync(PortfolioActor actor, Guid id, PortfolioTickRequest request,
        bool allowYahooFills, SwingPortfolioContextService source, CancellationToken ct, bool ownerCommand) =>
        MutateAsync<object>(actor, id, ownerCommand ? "manualPaperRun" : "execute", async (row, now) =>
        {
            RequireLegacyMonitorStrategy(row);
            if (actor.ScheduleJobId is not null && request.Slot is not ("morning" or "afternoon"))
                throw Conflict("Unattended Swing jobs cannot use manual or command slots.");
            if (request.RequestId == Guid.Empty || request.Observations is null or { Count: > 150 }
                || request.Slot is not ("morning" or "afternoon" or "intraday" or "close")
                || (request.Slot == "close") != request.CommandId.HasValue
                || (request.Slot == "intraday" && !request.WindowStart.HasValue))
                throw Invalid("Invalid tick request, slot, or observations.");
            var session = await PaperEvaluationSessionAsync(row, now, ct) ?? throw Conflict("No verified open exchange session.");
            var ticks = db.Set<PortfolioTick>().AsNoTracking().Where(x => x.PortfolioId == id);
            var byRequest = await ticks.SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
            DateTimeOffset? window = null;
            if (request.Slot != "close")
            {
                var span = TimeSpan.FromMinutes(5);
                var current = PaperEvaluationWindow(session, now);
                var slotAt = request.Slot switch
                {
                    "morning" => session.Open.AddMinutes(30),
                    "afternoon" => session.Close.AddMinutes(-30),
                    _ => (DateTimeOffset?)null
                };
                window = request.WindowStart ?? slotAt;
                if (window is null || window <= session.Open || window > session.Close
                    || window == session.Close && (now < session.Close || now >= session.Close.Add(FinalCandleGrace))
                    || (window.Value - session.Open).Ticks % span.Ticks != 0
                    || (slotAt.HasValue && slotAt != window))
                    throw Conflict("Invalid evaluation window for this session.");

                if (byRequest is not null && (byRequest.Session != session.Date
                    || (byRequest.WindowStart != window && !(byRequest.WindowStart is null && byRequest.Slot == request.Slot))))
                    throw Conflict("Request ID belongs to another run.");
                // Portfolio UPDLOCK/HOLDLOCK covers the lookup, fills, stops and receipt in one transaction.
                // Historical scheduled ticks have no stored receipt; do not re-execute them.
                var priorTick = byRequest ?? await ticks.SingleOrDefaultAsync(x => x.Session == session.Date
                    && (x.WindowStart == window || (x.WindowStart == null && x.Slot != "close"
                        && x.At >= window && x.At < window.Value.AddMinutes(5))), ct);
                if (priorTick is not null) return Replay(priorTick);
                if (window != current) throw Conflict("Tick is outside its current five-minute window.");
            }
            else if (byRequest is not null)
            {
                if (byRequest.Session != session.Date || byRequest.Slot != "close")
                    throw Conflict("Request ID belongs to another run.");
                return Replay(byRequest);
            }
            Revision(row, request.Revision);
            var observations = ParseObservations(row, session, request.Observations, now, allowYahooFills);
            if (window.HasValue)
                observations = observations.Where(kv => kv.Value.ObservedAt == window)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            var positions = await SwingPositions(row).Where(x => x.Status == "open").OrderBy(x => x.Ticker).ToListAsync(ct);
            var actions = new List<SwingRunAction>();
            if (request.CommandId is { } commandId)
            {
                var command = await db.Set<PortfolioCommand>().FirstOrDefaultAsync(x => x.PortfolioId == id && x.Id == commandId, ct)
                    ?? throw Missing();
                if (command.Status != "pending") throw Conflict("Close request is no longer pending.");
                var position = positions.SingleOrDefault(x => x.Id == command.PositionId) ?? throw Conflict("Position is not open.");
                if (!observations.TryGetValue(position.Ticker, out var quote))
                    throw Conflict("A fresh observation is required; close remains pending.");
                await ClosePositionAsync(row, actor, position, request.RequestId, quote, "user_close", now, ct);
                actions.Add(new("exit", "user_close", position.Ticker, position.Id, position.Quantity, quote.Price,
                    RealizedPnl: position.RealizedPnl));
            }
            else
            {
                var cleanup = await ReconcileWatchlistAsync(row, actor, session.Date, now, observations, actions, ct);
                // Subsequent eligibility queries in this same transaction must not see the old active status.
                if (cleanup != (0, 0)) await db.SaveChangesAsync(ct);
                var (label, current) = await ResolveRegimeAsync(row, session, now, ct);
                var riskOff = current && label == "risk_off";
                var cash = await CashAsync(row, ct);
                var queued = (await db.Set<PortfolioCommand>().Where(x => x.PortfolioId == id && x.Status == "pending")
                    .Select(x => x.PositionId).ToListAsync(ct)).ToHashSet();
                // Liquidation needs a verified regime and current holding marks, not a plan, scanner data, or SMA.
                var prior = riskOff ? null : await Openings(row, now).Where(x => x.Date < session.Date)
                    .OrderByDescending(x => x.Date).Select(x => (DateOnly?)x.Date).FirstOrDefaultAsync(ct);
                var evidence = prior is { } day ? await source.BuildAsync(row.Market, day, session.Open, ct,
                    additionalTickers: positions.Select(x => x.Ticker).Distinct(StringComparer.Ordinal).Take(250).ToArray()) : null;
                foreach (var position in positions)
                {
                    if (!observations.TryGetValue(position.Ticker, out var quote))
                    {
                        Event(row, actor, riskOff ? "risk_off_exit_skipped" : "protection_skipped",
                            $"{position.Ticker}: no permitted fresh observation.", now);
                        actions.Add(new("skip", riskOff ? "risk_off_no_fresh_mark" : "no_fresh_holding_mark", position.Ticker, position.Id));
                        continue;
                    }
                    if (riskOff || queued.Contains(position.Id))
                    {
                        var reason = riskOff ? "risk_off_exit" : "user_close";
                        cash += await ClosePositionAsync(row, actor, position, request.RequestId, quote, reason, now, ct);
                        actions.Add(new("exit", reason, position.Ticker, position.Id, position.Quantity, quote.Price,
                            RealizedPnl: position.RealizedPnl));
                        continue;
                    }
                    Mark(position, quote);
                    if (quote.Price > position.CurrentStop
                        && (position.CurrentStop >= position.Entry || quote.Price >= 2 * position.Entry - position.InitialStop))
                    {
                        var sma = evidence is { Ready: true } ? evidence.Sma10ByTicker.GetValueOrDefault(position.Ticker) : null;
                        var next = Math.Max(position.Entry, Math.Max(position.CurrentStop, decimal.Round(sma ?? position.CurrentStop, 6)));
                        if (next > position.CurrentStop)
                        {
                            actions.Add(new("stop_move", "protect_profit", position.Ticker, position.Id,
                                Price: quote.Price, PreviousStop: position.CurrentStop, Stop: next));
                            position.CurrentStop = next;
                            Event(row, actor, "stop_raised", $"{position.Ticker}: {next.ToString(CultureInfo.InvariantCulture)}", now);
                        }
                    }
                    if (quote.Price <= position.CurrentStop)
                    {
                        cash += await ClosePositionAsync(row, actor, position, request.RequestId, quote, "stop_exit", now, ct);
                        actions.Add(new("exit", "stop_exit", position.Ticker, position.Id, position.Quantity, quote.Price,
                            RealizedPnl: position.RealizedPnl));
                    }
                    else if (!actions.Any(a => a.PositionId == position.Id))
                        actions.Add(new("skip", "hold", position.Ticker, position.Id));
                }

                if (riskOff)
                {
                    actions.Add(new("skip", "risk_off"));
                    Event(row, actor, "entries_blocked", "Verified Risk Off: no new Swing entries or replacements.", now);
                }
                else
                {
                    var limit = current ? label switch { "risk_on" or "selective_risk_on" => SwingRotationPolicy.MaxOpenPositions,
                        "caution" or "mixed" => 1, _ => 0 } : 0;
                    await EnterPositionsAsync(row, actor, session, request.RequestId, positions, observations, cash,
                        limit, current ? label : "unverified", evidence, now, actions, ct);
                }
            }

            row.LastRunAt = now;
            Bump(row);
            var result = new SwingRunResult("processed", request.RequestId, session.Date, window, request.Slot, row.Revision, actions);
            result = result with { Telegram = await EnqueueTelegramSwingAsync(row, result, now, ct, actor.Worker != null) };
            db.Add(new PortfolioTick(id, request.RequestId, session.Date, request.Slot, now, window, JsonSerializer.Serialize(result)));
            // Evidence and notification snapshot reads must finish in the same candle.
            var finished = clock.GetUtcNow();
            var deadline = window == session.Close ? session.Close.Add(FinalCandleGrace) : session.Close;
            if (finished < now || finished >= deadline || (window.HasValue && PaperEvaluationWindow(session, finished) != window))
                throw Conflict("Session or evaluation window elapsed before the run completed.");
            if (actor.Worker is { } claim) await CompleteWorkerJobAsync(claim, finished, ct);
            return result;
        }, ct);

    private static SwingRunResult Replay(PortfolioTick tick)
    {
        if (tick.ResultJson is null) throw Conflict("Legacy run was already processed without a replay receipt.");
        var result = JsonSerializer.Deserialize<SwingRunResult>(tick.ResultJson)
            ?? throw new InvalidOperationException("Invalid stored Swing receipt.");
        return result with { Status = "already_processed" };
    }

    private static DateTimeOffset CurrentWindow(PortfolioExchangeSession session, DateTimeOffset now)
    {
        var elapsed = (now - session.Open).Ticks;
        return session.Open.AddTicks(elapsed - elapsed % TimeSpan.FromMinutes(5).Ticks);
    }

    private static DateTimeOffset PaperEvaluationWindow(PortfolioExchangeSession session, DateTimeOffset now) =>
        CurrentWindow(session, now < session.Close ? now : session.Close);

    private async Task EnterPositionsAsync(PaperPortfolio row, PortfolioActor actor, PortfolioExchangeSession session, Guid request,
        List<PortfolioPosition> positions, Dictionary<string, PortfolioObservedPrice> observations,
        decimal cash, int capacity, string regime, SwingPortfolioContextResult? evidence, DateTimeOffset now,
        List<SwingRunAction> actions, CancellationToken ct)
    {
        var plan = await SessionPlans(row, session, now).AsNoTracking().SingleOrDefaultAsync(ct);
        if (plan is null || capacity == 0 || evidence is not { Ready: true })
        {
            actions.Add(new("skip", plan is null ? "no_current_plan" : capacity == 0
                ? "regime_blocks_entries" : "evidence_unavailable"));
            Event(row, actor, "entries_blocked", plan is null ? "No current next-session plan."
                : capacity == 0 ? $"Regime {regime} is unverified or does not permit entries." : "Session evidence unavailable.", now);
            return;
        }
        if (plan.AsOfSession != evidence.AsOfSession)
        {
            actions.Add(new("skip", "plan_evidence_mismatch"));
            Event(row, actor, "entries_blocked", "The current plan does not match the prior exchange session.", now);
            return;
        }
        var candidates = CandidateSet(evidence);
        var open = positions.Where(x => x.Status == "open").ToArray();
        if (open.Any(x => !observations.ContainsKey(x.Ticker)))
        {
            actions.Add(new("skip", "missing_holding_marks"));
            Event(row, actor, "entries_blocked", "Fresh marks are missing for one or more open holdings.", now);
            return;
        }
        var openCount = open.Length;
        var atRisk = open.Count(x => x.CurrentStop < x.Entry);
        var equity = cash + open.Sum(x => x.Quantity * observations[x.Ticker].Price);
        var items = await ActiveItems(row, session.Date, now)
            .OrderBy(x => x.ReviewPriority ?? x.Rank).ThenByDescending(x => x.PlanId == plan.Id).ThenBy(x => x.FirstSession)
            .ThenBy(x => x.Ticker).ToListAsync(ct);
        var origins = items.Select(i => i.PlanId).Append(plan.Id).Distinct().ToArray();
        var selections = (await db.Set<PortfolioPlanSelection>().AsNoTracking()
            .Where(x => x.PortfolioId == row.Id && origins.Contains(x.PlanId)).ToListAsync(ct)).ToDictionary(x => (x.PlanId, x.Ticker));
        var planTheses = (await db.Set<SwingEntryThesis>()
            .Where(x => x.PortfolioId == row.Id && origins.Contains(x.PlanId)).ToListAsync(ct)).ToDictionary(x => (x.PlanId, x.Ticker));
        // A prior plan's replacement comparison is historical, not current authority to sell a holding.
        var nominations = planTheses.Values.Where(x => x.PlanId == plan.Id && x.ReplacementPositionId != null).Take(2).ToArray();
        var nomination = nominations.Length == 1 ? nominations[0] : null;
        void Skip(string reason, string ticker, decimal? price = null)
        {
            actions.Add(new("skip", reason, ticker, Price: price));
            var detail = reason switch
            {
                "outside_entry_band" => "outside planned entry band",
                "below_entry_band" => "below planned entry band",
                "no_fresh_entry_mark" => "no permitted fresh observation",
                "eligibility_changed" => "eligibility or stop evidence changed",
                _ => reason.Replace('_', ' ')
            };
            Event(row, actor, "entry_skipped", $"{ticker}: {detail}.", now);
        }
        if (nomination is not null && !items.Any(x => x.Ticker == nomination.Ticker))
        {
            var status = await db.Set<PortfolioWatchItem>().AsNoTracking()
                .Where(x => x.Id == nomination.WatchItemId && x.PortfolioId == row.Id && x.PlanId == plan.Id)
                .Select(x => x.Status).SingleOrDefaultAsync(ct);
            if (status != "converted") Skip(status == "removed" ? "nomination_removed" : "nomination_not_active", nomination.Ticker);
        }
        if (items.Count == 0) actions.Add(new("skip", "empty_watchlist"));
        // A separate user-close request can precede this scheduled tick on the same candle.
        var window = CurrentWindow(session, now);
        var eligibleFrom = await WatchItemAdmissionTimesAsync(row.Id, origins, ct);
        var unavailable = (await SwingPositions(row).AsNoTracking().Where(x => x.ClosedAt >= window)
            .Select(x => x.Ticker).ToListAsync(ct)).Concat(positions.Select(x => x.Ticker)).ToHashSet(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.ReviewState is "suspend" or "review_unavailable")
            {
                Skip(item.ReviewState == "suspend" ? "entry_suspended_by_review" : "review_evidence_unavailable", item.Ticker);
                continue;
            }
            if (!eligibleFrom.TryGetValue((item.PlanId, item.Ticker), out var admitted)
                || admitted > window.AddMinutes(-5))
            {
                Skip("awaiting_first_full_candle", item.Ticker);
                continue;
            }
            if (unavailable.Contains(item.Ticker))
            {
                Skip("held_or_closed_this_run", item.Ticker);
                continue;
            }
            selections.TryGetValue((item.PlanId, item.Ticker), out var selection);
            var nominated = item.PlanId == plan.Id && nomination?.Ticker == item.Ticker;
            if (nominated && (nomination!.WatchItemId != item.Id || (item.ReviewPriority ?? item.Rank) != 1 || selection is null)
                || selection is not null && (selection.Rank != item.Rank || selection.Stop != item.Stop
                    || selection.Trigger != item.Trigger || selection.MaxEntry != item.MaxEntry || selection.MaxQuantity != item.MaxQuantity))
            {
                Skip(nominated ? "nomination_changed" : "selection_changed", item.Ticker);
                continue;
            }
            // Same-session selections retain their current evidence checks. A carried selection's
            // confirmed stop belongs to its original plan; it need not appear in a later scanner.
            if ((item.PlanId == plan.Id || selection is null) && (!candidates.TryGetValue(item.Ticker, out var candidate)
                || !(selection is null ? candidate.ConfirmedSwingLows.Values.Contains(item.Stop)
                    : candidate.ConfirmedSwingLows.TryGetValue(selection.StopEvidenceId, out var stop) && stop == item.Stop)))
            {
                Skip("eligibility_changed", item.Ticker);
                continue;
            }
            if (!observations.TryGetValue(item.Ticker, out var quote))
            {
                Skip("no_fresh_entry_mark", item.Ticker);
                continue;
            }
            if (quote.Price < item.Trigger || quote.Price > item.MaxEntry)
            {
                Skip(quote.Price < item.Trigger ? "below_entry_band" : "outside_entry_band", item.Ticker, quote.Price);
                continue;
            }
            var allocationPct = PositionAllocationPct(item.Confidence, regime, row.MaxPositionAllocationPct);
            var quantity = EntryQuantity(cash, equity, quote.Price, item.Stop, item.MaxQuantity, allocationPct);
            var block = openCount >= SwingRotationPolicy.MaxOpenPositions ? "total_capacity"
                : atRisk >= capacity ? "risk_capacity" : quantity == 0 ? "risk_or_cash_limit" : null;
            var newId = Guid.NewGuid();
            PortfolioPosition? replaced = null;
            if (block is not null)
            {
                if (!nominated)
                {
                    Skip(block, item.Ticker);
                    continue;
                }
                var nominee = positions.SingleOrDefault(x => x.Id == nomination!.ReplacementPositionId);
                var rejection = await RotationBlockAsync(row, nominee, observations, quote, openCount, atRisk, capacity, now, ct);
                if (rejection is not null)
                {
                    Skip(rejection, item.Ticker);
                    continue;
                }
                var exitQuote = observations[nominee!.Ticker];
                var exitFee = PortfolioStopRisk.FeePerShare(exitQuote.Price) * nominee.Quantity;
                var proceeds = exitQuote.Price * nominee.Quantity - exitFee;
                quantity = EntryQuantity(cash + proceeds, equity - exitFee, quote.Price, item.Stop, item.MaxQuantity, allocationPct);
                if (quantity == 0)
                {
                    Skip("replacement_risk_or_cash_limit", item.Ticker);
                    continue;
                }
                // Both fills are now executable. All mutations and the receipt share the portfolio lock/transaction.
                replaced = nominee;
                cash += await ClosePositionAsync(row, actor, nominee, request, exitQuote, "rotation_exit", now, ct,
                    replacementTicker: item.Ticker);
                equity -= exitFee;
                --openCount;
                --atRisk;
                actions.RemoveAll(a => a.PositionId == nominee.Id && a.Reason == "hold");
                actions.Add(new("exit", "rotation_exit", nominee.Ticker, nominee.Id, nominee.Quantity, exitQuote.Price,
                    RelatedPositionId: newId, RealizedPnl: nominee.RealizedPnl, ReplacementReason: nomination!.ReplacementReason));
            }
            var fee = PortfolioStopRisk.FeePerShare(quote.Price) * quantity;
            var cost = quote.Price * quantity + fee;
            var position = new PortfolioPosition
            {
                Id = newId, PortfolioId = row.Id, WatchItemId = item.Id, Ticker = item.Ticker,
                Quantity = quantity, Entry = quote.Price, InitialStop = item.Stop, CurrentStop = item.Stop,
                OpenedAt = now, EntryCost = cost
            };
            Mark(position, quote);
            var entryReason = replaced is not null ? "rotation_entry" : nominated ? "rotation_not_needed" : "within_entry_band";
            actions.Add(new("entry", entryReason, position.Ticker, position.Id, quantity, quote.Price,
                Stop: item.Stop, RelatedPositionId: replaced?.Id,
                ReplacementReason: replaced is not null ? nomination!.ReplacementReason : null,
                AllocationCapPct: allocationPct, AllocationPct: 100m * cost / equity,
                PlannedRiskPct: 100m * PortfolioStopRisk.Amount(cost, quantity, item.Stop) / equity));
            db.Add(position);
            if (planTheses.TryGetValue((item.PlanId, item.Ticker), out var thesis)) thesis.BindFill(position, item);
            db.Add(new PortfolioFill(Guid.NewGuid(), row.Id, position.Id, request, "buy", quantity, quote.Price,
                fee, quote.Source, quote.ObservedAt, now));
            Ledger(row, Guid.NewGuid(), "entry", -cost, position.Ticker, now);
            if (replaced is null)
                Event(row, actor, "paper_entry", $"{position.Ticker} × {quantity}, regime {regime}.", now);
            else
            {
                var detail = $"{position.Ticker} × {quantity} replaced {replaced.Ticker} in {request}. {nomination!.ReplacementReason}";
                Event(row, actor, "rotation_entry", detail[..Math.Min(detail.Length, 500)], now);
            }
            item.Status = "converted";
            cash -= cost;
            equity -= fee;
            atRisk++;
            openCount++;
            unavailable.Add(item.Ticker);
        }
    }

    private async Task<string?> RotationBlockAsync(PaperPortfolio row, PortfolioPosition? holding,
        Dictionary<string, PortfolioObservedPrice> marks, PortfolioObservedPrice entryQuote,
        int openCount, int atRisk, int capacity, DateTimeOffset now, CancellationToken ct)
    {
        if (holding is not { Status: "open" }) return "nominee_no_longer_open";
        if (!marks.TryGetValue(holding.Ticker, out var mark) || mark.ObservedAt != entryQuote.ObservedAt)
            return "no_fresh_nominee_mark";
        if (holding.CurrentStop >= holding.Entry) return "nominee_protected";
        if (openCount > SwingRotationPolicy.MaxOpenPositions || atRisk > capacity) return "replacement_above_capacity";
        var completed = await CompletedSwingSessionsAsync(row, holding.OpenedAt, now, ct);
        if (completed < SwingRotationPolicy.ReviewSessions) return "nominee_too_young";
        return SwingRotationPolicy.IsReviewEligible(holding, completed, mark.Price) ? null : "nominee_not_stalled";
    }

    internal static decimal PositionAllocationPct(decimal confidence, string regime, int configuredMaximumPct)
    {
        if (confidence is < 0m or > 100m) throw new ArgumentOutOfRangeException(nameof(confidence));
        if (configuredMaximumPct is < 5 or > 20) throw new ArgumentOutOfRangeException(nameof(configuredMaximumPct));

        var confidenceLimit = confidence switch
        {
            < 60m => 5m,
            < 75m => 10m,
            < 90m => 15m,
            _ => 20m
        };
        var regimeLimit = regime switch
        {
            "risk_on" => 20m,
            "selective_risk_on" => 15m,
            "caution" or "mixed" => 10m,
            _ => 0m
        };
        return Math.Min(configuredMaximumPct, Math.Min(confidenceLimit, regimeLimit));
    }

    internal static int EntryQuantity(decimal cash, decimal equity, decimal price, decimal stop, int ceiling,
        decimal allocationPct = 20m)
    {
        if (allocationPct is < 0m or > 20m) throw new ArgumentOutOfRangeException(nameof(allocationPct));
        if (cash <= 0m || equity <= 0m || stop <= 0m || price <= stop || ceiling <= 0 || allocationPct == 0m) return 0;
        var unit = price + PortfolioStopRisk.FeePerShare(price);
        var risk = PortfolioStopRisk.Amount(unit, 1, stop);
        var notionalBudget = equity * allocationPct / 100m;
        var cashBudget = Math.Min(cash, notionalBudget);
        var cashCap = cashBudget >= unit * ceiling ? ceiling : decimal.Floor(cashBudget / unit);
        var budget = equity * 0.02m;
        var riskCap = budget >= risk * ceiling ? ceiling : decimal.Floor(budget / risk);
        var units = (int)Math.Min(cashCap, riskCap);
        return units > 0 && (units * risk > budget || units * unit > cash || units * unit > notionalBudget)
            ? units - 1 : units;
    }

    private async Task<decimal> ClosePositionAsync(PaperPortfolio row, PortfolioActor actor, PortfolioPosition position,
        Guid request, PortfolioObservedPrice quote, string reason, DateTimeOffset now, CancellationToken ct, string? replacementTicker = null)
    {
        var fee = PortfolioStopRisk.FeePerShare(quote.Price) * position.Quantity;
        var proceeds = quote.Price * position.Quantity - fee;
        Mark(position, quote);
        position.Status = "closed";
        position.ClosedAt = now;
        position.RealizedPnl = proceeds - position.EntryCost;
        db.Add(new PortfolioFill(Guid.NewGuid(), row.Id, position.Id, request, "sell", position.Quantity, quote.Price, fee,
            quote.Source, quote.ObservedAt, now));
        if (proceeds != 0m) Ledger(row, Guid.NewGuid(), "exit", proceeds, position.Ticker, now);
        await ResolveCommandsAsync(row, position.Id, "completed", ct);
        var detail = replacementTicker is not null ? FormattableString.Invariant(
            $"{position.Ticker} × {position.Quantity} sold for {replacementTicker} in {request}; realized net P&L {position.RealizedPnl} {row.Currency}.")
            : reason == "risk_off_exit" ? FormattableString.Invariant(
                $"{position.Ticker} × {position.Quantity} exited on verified Risk Off at {quote.Price}; realized net P&L {position.RealizedPnl} {row.Currency}.")
            : position.Ticker;
        Event(row, actor, reason, detail, now);
        return proceeds;
    }

    private static void Mark(PortfolioPosition position, PortfolioObservedPrice quote)
    {
        position.LastPrice = quote.Price;
        position.MarkAt = quote.ObservedAt;
        position.Source = quote.Source;
    }

    private static Dictionary<string, PortfolioObservedPrice> ParseObservations(PaperPortfolio row,
        PortfolioExchangeSession session, IReadOnlyList<PortfolioObservedPrice> values, DateTimeOffset now, bool allowYahoo)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var output = new Dictionary<string, PortfolioObservedPrice>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (value is null || !ValidTicker(value.Ticker) || !set.Add(value.Ticker)
                || value.Price <= 0m || value.Price > 1_000_000_000m || !Money(value.Price)
                || value.Source is not ("zerodha" or "sahi" or "yahoo"))
                throw Invalid("Malformed or duplicate observation.");
            if (value.Source == "yahoo" ? !allowYahoo : row.Market != "india") continue;
            if (value.ObservedAt < session.Open || value.ObservedAt > now || now - value.ObservedAt > TimeSpan.FromMinutes(6))
                continue;
            output.Add(value.Ticker, value);
        }
        return output;
    }

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));
    private static bool ValidTicker(string? ticker) => ticker is { Length: > 0 and <= 30 }
        && ticker.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || ".-&".Contains(c));
}
