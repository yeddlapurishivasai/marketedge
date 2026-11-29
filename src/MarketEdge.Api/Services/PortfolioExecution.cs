using System.Globalization;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private IQueryable<PortfolioExchangeSession> Calendar(PaperPortfolio row) =>
        db.Set<PortfolioExchangeSession>().AsNoTracking().Where(x => x.Market == row.Market);

    private Task<PortfolioExchangeSession?> OpenSessionAsync(PaperPortfolio row, DateTimeOffset now, CancellationToken ct) =>
        Calendar(row).SingleOrDefaultAsync(x => x.Open <= now && now < x.Close && x.VerifiedAt <= now, ct);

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
        var prior = await Calendar(row).Where(x => x.Date < session.Date && x.VerifiedAt <= now)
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
        MutateAsync<object>(actor, id, "execute", async (row, now) =>
        {
            RequireLegacyMonitorStrategy(row);
            if (request.RequestId == Guid.Empty || request.Observations is null or { Count: > 150 }
                || request.Slot is not ("morning" or "afternoon" or "intraday" or "close")
                || (request.Slot == "close") != request.CommandId.HasValue
                || (request.Slot == "intraday" && !request.WindowStart.HasValue))
                throw Invalid("Invalid tick request, slot, or observations.");
            var session = await OpenSessionAsync(row, now, ct) ?? throw Conflict("No verified open exchange session.");
            var ticks = db.Set<PortfolioTick>().AsNoTracking().Where(x => x.PortfolioId == id);
            var byRequest = await ticks.SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
            DateTimeOffset? window = null;
            if (request.Slot != "close")
            {
                var span = TimeSpan.FromMinutes(5);
                var current = CurrentWindow(session, now);
                var slotAt = request.Slot switch
                {
                    "morning" => session.Open.AddMinutes(30),
                    "afternoon" => session.Close.AddMinutes(-30),
                    _ => (DateTimeOffset?)null
                };
                window = request.WindowStart ?? slotAt;
                if (window is null || window <= session.Open || window >= session.Close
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
                actions.Add(new("exit", "user_close", position.Ticker, position.Id, position.Quantity, quote.Price));
            }
            else
            {
                var cash = await CashAsync(row, ct);
                var queued = (await db.Set<PortfolioCommand>().Where(x => x.PortfolioId == id && x.Status == "pending")
                    .Select(x => x.PositionId).ToListAsync(ct)).ToHashSet();
                var prior = await Calendar(row).Where(x => x.Date < session.Date && x.VerifiedAt <= now)
                    .OrderByDescending(x => x.Date).Select(x => (DateOnly?)x.Date).FirstOrDefaultAsync(ct);
                var evidence = prior is { } day ? await source.BuildAsync(row.Market, day, session.Open, ct,
                    additionalTickers: positions.Select(x => x.Ticker).Distinct(StringComparer.Ordinal).Take(250).ToArray()) : null;
                foreach (var position in positions)
                {
                    if (!observations.TryGetValue(position.Ticker, out var quote))
                    {
                        Event(row, actor, "protection_skipped", $"{position.Ticker}: no permitted fresh observation.", now);
                        actions.Add(new("skip", "no_fresh_holding_mark", position.Ticker, position.Id));
                        continue;
                    }
                    if (queued.Contains(position.Id))
                    {
                        cash += await ClosePositionAsync(row, actor, position, request.RequestId, quote, "user_close", now, ct);
                        actions.Add(new("exit", "user_close", position.Ticker, position.Id, position.Quantity, quote.Price));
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
                        actions.Add(new("exit", "stop_exit", position.Ticker, position.Id, position.Quantity, quote.Price));
                    }
                    else if (!actions.Any(a => a.PositionId == position.Id))
                        actions.Add(new("skip", "hold", position.Ticker, position.Id));
                }

                var (label, current) = await ResolveRegimeAsync(row, session, now, ct);
                var limit = current ? label switch { "risk_on" or "selective_risk_on" => 3, "caution" => 1, _ => 0 } : 0;
                await EnterPositionsAsync(row, actor, session, request.RequestId, positions, observations, cash,
                    limit, label, evidence, now, actions, ct);
            }

            // Evidence reads may span a candle boundary. Roll back instead of committing stale marks.
            var finished = clock.GetUtcNow();
            if (finished < now || finished >= session.Close || (window.HasValue && CurrentWindow(session, finished) != window))
                throw Conflict("Session or evaluation window elapsed before the run completed.");
            row.LastRunAt = now;
            Bump(row);
            var result = new SwingRunResult("processed", request.RequestId, session.Date, window, request.Slot, row.Revision, actions);
            db.Add(new PortfolioTick(id, request.RequestId, session.Date, request.Slot, now, window, JsonSerializer.Serialize(result)));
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

    private async Task EnterPositionsAsync(PaperPortfolio row, PortfolioActor actor, PortfolioExchangeSession session, Guid request,
        List<PortfolioPosition> positions, Dictionary<string, PortfolioObservedPrice> observations,
        decimal cash, int capacity, string regime, SwingPortfolioContextResult? evidence, DateTimeOffset now,
        List<SwingRunAction> actions, CancellationToken ct)
    {
        var plan = await db.Set<PortfolioPlan>().AsNoTracking().SingleOrDefaultAsync(x => x.PortfolioId == row.Id
            && x.Active && x.TargetSession == session.Date && x.ProfileVersion == row.ProfileVersion && x.At < session.Open, ct);
        if (plan is null || capacity == 0 || evidence is not { Ready: true })
        {
            actions.Add(new("skip", plan is null ? "no_current_plan" : capacity == 0 ? "regime_blocks_entries" : "evidence_unavailable"));
            Event(row, actor, "entries_blocked", plan is null ? "No current next-session plan."
                : capacity == 0 ? "Current verified regime does not permit entries." : "Session evidence unavailable.", now);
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
        var atRisk = open.Count(x => x.CurrentStop < x.Entry);
        var equity = cash + open.Sum(x => x.Quantity * observations[x.Ticker].Price);
        var items = await db.Set<PortfolioWatchItem>().Where(x => x.PortfolioId == row.Id && x.PlanId == plan.Id
            && x.Status == "active" && x.FirstSession <= session.Date && x.LastSession >= session.Date)
            .OrderBy(x => x.Rank).ThenBy(x => x.Ticker).Take(100).ToListAsync(ct);
        if (items.Count == 0) actions.Add(new("skip", "empty_watchlist"));
        foreach (var item in items)
        {
            if (atRisk >= capacity)
            {
                actions.Add(new("skip", "risk_capacity", item.Ticker));
                continue;
            }
            if (positions.Any(x => x.Ticker == item.Ticker))
            {
                actions.Add(new("skip", "held_or_closed_this_run", item.Ticker));
                continue;
            }
            if (!candidates.TryGetValue(item.Ticker, out var candidate)
                || !candidate.ConfirmedSwingLows.Values.Contains(item.Stop))
            {
                actions.Add(new("skip", "eligibility_changed", item.Ticker));
                Event(row, actor, "entry_skipped", $"{item.Ticker}: eligibility or stop evidence changed.", now);
                continue;
            }
            if (!observations.TryGetValue(item.Ticker, out var quote))
            {
                actions.Add(new("skip", "no_fresh_entry_mark", item.Ticker));
                Event(row, actor, "entry_skipped", $"{item.Ticker}: no permitted fresh observation.", now);
                continue;
            }
            if (quote.Price < item.Trigger || quote.Price > item.MaxEntry)
            {
                actions.Add(new("skip", "outside_entry_band", item.Ticker, Price: quote.Price));
                Event(row, actor, "entry_skipped", $"{item.Ticker}: outside planned entry band.", now);
                continue;
            }
            var quantity = EntryQuantity(cash, equity, quote.Price, item.Stop, item.MaxQuantity);
            if (quantity == 0)
            {
                actions.Add(new("skip", "risk_or_cash_limit", item.Ticker));
                continue;
            }
            var fee = PortfolioStopRisk.FeePerShare(quote.Price) * quantity;
            var cost = quote.Price * quantity + fee;
            var position = new PortfolioPosition
            {
                Id = Guid.NewGuid(), PortfolioId = row.Id, WatchItemId = item.Id, Ticker = item.Ticker,
                Quantity = quantity, Entry = quote.Price, InitialStop = item.Stop, CurrentStop = item.Stop,
                OpenedAt = now, EntryCost = cost
            };
            Mark(position, quote);
            actions.Add(new("entry", "within_entry_band", position.Ticker, position.Id, quantity, quote.Price, Stop: item.Stop));
            db.Add(position);
            db.Add(new PortfolioFill(Guid.NewGuid(), row.Id, position.Id, request, "buy", quantity, quote.Price,
                fee, quote.Source, quote.ObservedAt, now));
            Ledger(row, Guid.NewGuid(), "entry", -cost, position.Ticker, now);
            Event(row, actor, "paper_entry", $"{position.Ticker} × {quantity}, regime {regime}.", now);
            item.Status = "converted";
            cash -= cost;
            equity -= fee;
            atRisk++;
        }
    }

    internal static int EntryQuantity(decimal cash, decimal equity, decimal price, decimal stop, int ceiling)
    {
        if (cash <= 0m || equity <= 0m || stop <= 0m || price <= stop || ceiling <= 0) return 0;
        var unit = price + PortfolioStopRisk.FeePerShare(price);
        var risk = PortfolioStopRisk.Amount(unit, 1, stop);
        var cashCap = cash >= unit * ceiling ? ceiling : decimal.Floor(cash / unit);
        var budget = equity * 0.02m;
        var riskCap = budget >= risk * ceiling ? ceiling : decimal.Floor(budget / risk);
        var units = (int)Math.Min(cashCap, riskCap);
        return units > 0 && (units * risk > budget || units * unit > cash) ? units - 1 : units;
    }

    private async Task<decimal> ClosePositionAsync(PaperPortfolio row, PortfolioActor actor, PortfolioPosition position,
        Guid request, PortfolioObservedPrice quote, string reason, DateTimeOffset now, CancellationToken ct)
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
        Event(row, actor, reason, position.Ticker, now);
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
                || value.Source is not ("zerodha" or "yahoo"))
                throw Invalid("Malformed or duplicate observation.");
            if (value.Source == "zerodha" && row.Market != "india" || value.Source == "yahoo" && !allowYahoo) continue;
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
