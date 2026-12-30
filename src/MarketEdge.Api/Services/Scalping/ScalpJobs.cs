using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record ScalpWork(PortfolioActor Owner, Guid PortfolioId, bool Simulation);

public sealed partial class PortfolioService
{
    public async Task<ScalpWork[]> DiscoverScalpsAsync(bool simulation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var runs = db.Set<ScalpRun>().AsNoTracking().Where(r => r.Simulation == simulation && r.Active);
        var settings = db.Set<ScalpConfiguration>();
        if (!simulation)
            await settings.Where(s => s.Heartbeat == null || s.Heartbeat < now.AddSeconds(-30))
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.Heartbeat, now), ct);
        var books = await (from s in settings.AsNoTracking()
                           join p in db.Set<PaperPortfolio>() on s.PortfolioId equals p.Id
                           join a in db.Set<PortfolioAutomation>() on p.Id equals a.PortfolioId
                           where p.Strategy == ScalpSession.Strategy && !p.Archived && p.TenantId == a.TenantId &&
                               !runs.Any(r => r.PortfolioId == p.Id && r.LeaseUntil > now)
                           select new
                           {
                               p.TenantId, p.OwnerId, p.Id, p.Market, a.Session, a.StartedAt, a.AutoStart,
                               Active = runs.Any(r => r.PortfolioId == p.Id),
                               Restart = s.StopRequestedAt == null && a.StartedAt != null &&
                                   db.Set<ScalpRun>().Any(r => r.PortfolioId == p.Id && !r.Simulation &&
                                       r.Session == a.Session && !r.Active && r.Status == "stopped"),
                               Latest = db.Set<ScalpRun>().Where(r => r.PortfolioId == p.Id && !r.Simulation)
                                   .Max(r => (DateOnly?)r.Session)
                           }).ToArrayAsync(ct);
        var work = new List<ScalpWork>();
        foreach (var b in books)
        {
            if (!b.Active)
            {
                var day = ExchangeDay(b.Market, now);
                if (simulation || !(b.Session == day ? b.StartedAt.HasValue : b.AutoStart)) continue;
                if (b.Latest == day && !(b.Session == day && b.Restart)) continue;
                var hours = RegularHours(b.Market, day);
                if (now < hours.Open || now >= hours.Close.AddMinutes(-20)) continue;
                try
                {
                    if (now >= FeedHours.For(b.Market, day, config).Close.AddMinutes(-20)) continue;
                }
                catch (PortfolioError ex)
                {
                    await settings.Where(s => s.PortfolioId == b.Id && s.Problem != ex.Message)
                        .ExecuteUpdateAsync(set => set.SetProperty(s => s.Problem, ex.Message), ct);
                    continue;
                }
            }
            work.Add(new(new(b.TenantId, b.OwnerId), b.Id, simulation));
        }
        return [.. work];
    }

    private Task<ScalpRun?> ClaimScalp(ScalpWork work, CancellationToken ct) =>
        MutateAsync<ScalpRun?>(work.Owner, work.PortfolioId, null, async (book, now) =>
        {
            RequireScalp(book);
            if (!await DataOwnerEnabled(book, ct)) return null;
            var s = await db.Set<ScalpConfiguration>().FindAsync([book.Id], ct) ?? throw Missing();
            var a = await db.Set<PortfolioAutomation>().FindAsync([book.Id], ct) ?? throw Missing();
            if (book.TenantId != a.TenantId) throw Missing();
            var runs = db.Set<ScalpRun>().Where(r => r.PortfolioId == book.Id && r.Simulation == work.Simulation);
            var run = await runs.SingleOrDefaultAsync(r => r.Active, ct);
            if (run?.LeaseUntil > now) return null;
            if (run is { OpenTrade: false } && !work.Simulation &&
                DailyStop(book.Market, run.Session, s.StopRequestedAt) is { } requested)
            {
                await StopFlatSession(book, run, requested, now, ct);
                return null;
            }
            if (run == null)
            {
                var day = ExchangeDay(book.Market, now);
                if (work.Simulation || !(a.Session == day ? a.StartedAt.HasValue : a.AutoStart)) return null;
                var existing = await runs.SingleOrDefaultAsync(r => r.Session == day, ct);
                if (existing != null && (existing.Status != "stopped" || a.Session != day || s.StopRequestedAt != null))
                    return null;
                var hours = FeedHours.For(book.Market, day, config);
                if (now < hours.Open || now >= hours.Close.AddMinutes(-20)) return null;
                await ValidateScalpFeed(book, a.AccountId, now, ct);
                var model = await ScalpModel(book.TenantId, a.ModelId, s.ModelVersion, ct);
                if (existing != null)
                {
                    var state = await ValidateRestart(book, existing, a, s, now, ct);
                    var previous = state.Events.Count;
                    var restart = new Observation(now, Restart: true);
                    state.Step(restart);
                    state.Cursor++;
                    existing.LeaseId = Guid.NewGuid();
                    existing.SettingsVersion = a.Version;
                    s.Problem = null;
                    await StoreCheckpoint(book, existing, state, [restart], previous, now, false, ct);
                    return existing;
                }
                if (a.Session != day)
                {
                    a.Session = day;
                    a.StartedAt = now;
                    a.Version++;
                }
                run = NewRun(a, s, model, day, now);
                run.AccountId = a.AccountId;
                db.Add(run);
            }
            run.Version++;
            run.LeaseId = Guid.NewGuid();
            run.LeaseUntil = now.AddMinutes(2);
            run.Status = !work.Simulation && DailyStop(book.Market, run.Session, s.StopRequestedAt) != null
                ? "stopping" : "running";
            if (!work.Simulation) s.Problem = null;
            return run;
        }, ct);

    private async Task<PortfolioAutomation> CheckLease(ScalpRun run, PaperPortfolio book, DateTimeOffset now,
        bool entering, CancellationToken ct)
    {
        RequireScalp(book);
        if (!await db.Set<ScalpRun>().AsNoTracking().AnyAsync(x => x.Id == run.Id && x.PortfolioId == book.Id &&
            x.Active && x.Version == run.Version && x.LeaseId == run.LeaseId && x.LeaseUntil > now, ct))
            throw Conflict("Scalping lease expired.");
        var a = await db.Set<PortfolioAutomation>().AsNoTracking()
            .SingleAsync(x => x.TenantId == book.TenantId && x.PortfolioId == book.Id, ct);
        if (entering)
        {
            if (!await DataOwnerEnabled(book, ct)) throw Conflict("Data owner access changed.");
            await ScalpModel(book.TenantId, run.ModelId, run.ModelVersion, ct);
            if (!run.Simulation)
            {
                if (a.Session != run.Session || a.StartedAt == null || a.Version != run.SettingsVersion ||
                    a.AccountId != run.AccountId || a.ModelId != run.ModelId || run.Session != ExchangeDay(book.Market, now))
                    throw Conflict("Daily entries paused or configuration changed.");
                await ValidateScalpFeed(book, run.AccountId, now, ct);
                if (run.AccountId.HasValue && !await db.BrokerAccounts.AnyAsync(x => x.Id == run.AccountId &&
                    x.OwnerId == book.OwnerId && x.TenantId == book.TenantId && x.Version == run.AccountVersion, ct))
                    throw Conflict("India data session changed. Reconnect before continuing.");
            }
        }
        return a;
    }

    private static byte[] Pack(List<Observation> batch)
    {
        using var bytes = new MemoryStream();
        using (var zip = new BrotliStream(bytes, CompressionLevel.Fastest, true))
            JsonSerializer.Serialize(zip, batch);
        return bytes.ToArray();
    }

    private static Observation[] Unpack(byte[] payload)
    {
        using var zip = new BrotliStream(new MemoryStream(payload), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Observation[]>(zip) ?? throw Conflict("Invalid session recording.");
    }

    private async Task<DateTimeOffset?> ReadStop(ScalpRun run, string market, CancellationToken ct)
    {
        var at = await db.Set<ScalpConfiguration>().AsNoTracking().Where(s => s.PortfolioId == run.PortfolioId)
            .Select(s => s.StopRequestedAt).SingleAsync(ct);
        return DailyStop(market, run.Session, at);
    }

    private static void RecordStop(ScalpSession state, List<Observation> batch, DateTimeOffset requested, DateTimeOffset now)
    {
        var stop = new Observation(now, StopRequestedAt: requested);
        batch.Add(stop);
        state.Step(stop);
        state.Cursor++;
    }

    // A flat run needs no market data, even if the worker lost its feed or a late entry was fenced out.
    private async Task StopFlatSession(PaperPortfolio book, ScalpRun run, DateTimeOffset requested,
        DateTimeOffset now, CancellationToken ct)
    {
        var state = ScalpSession.Read(run.State);
        if (state.Position != null) throw Conflict("Cannot stop without exit evidence.");
        var previous = state.Events.Count;
        var batch = new List<Observation>();
        RecordStop(state, batch, requested, now);
        Bump(book);
        book.LastRunAt = now;
        await StoreCheckpoint(book, run, state, batch, previous, now, false, ct);
    }

    private async Task Checkpoint(ScalpWork work, ScalpRun run, ScalpSession state, List<Observation> batch,
        int previous, CancellationToken ct)
    {
        var entry = state.Events.Skip(previous).Any(e => e.Kind == "entry");
        await MutateAsync(work.Owner, work.PortfolioId, null, async (book, now) =>
        {
            var requested = !work.Simulation && !state.Finished && state.StopRequestedAt == null
                ? await ReadStop(run, book.Market, ct) : null;
            var a = await CheckLease(run, book, now, entry || state.Pending != null && requested == null, ct);
            if (!run.Simulation)
            {
                if (requested.HasValue) RecordStop(state, batch, requested.Value, now);
                else if (a.StartedAt == null) state.CancelEntry(now, "Paused by owner.");
                var newEvents = state.Events.Skip(previous).ToArray();
                if (entry && book.Market == "india" && newEvents.Any(e => e.Kind == "entry" &&
                    now - e.At > TimeSpan.FromSeconds(3)))
                    throw Conflict("Entry observation expired before commit.");
                run.SettingsVersion = a.Version;
                var cashEvents = newEvents.Where(e => e.Kind is "entry" or "exit" or "reconciled").ToArray();
                if (book.Market == "india" && cashEvents.Length > 0)
                {
                    var available = await CashAsync(book, ct);
                    foreach (var change in cashEvents)
                    {
                        if (change.Cash is not decimal balance) throw Conflict("Missing paper cash balance.");
                        var delta = balance - available;
                        if (delta != 0) Ledger(book, Guid.NewGuid(), "scalp_" + change.Kind, delta, "NIFTY " + change.Side, now);
                        available = balance;
                    }
                }
                if (newEvents.Length > 0)
                {
                    Bump(book);
                    book.LastRunAt = now;
                }
            }
            await StoreCheckpoint(book, run, state, batch, previous, now, !run.Simulation && a.StartedAt == null, ct);
            return true;
        }, ct);
        batch.Clear();
    }

    private async Task StoreCheckpoint(PaperPortfolio book, ScalpRun run, ScalpSession state, List<Observation> batch,
        int previous, DateTimeOffset now, bool paused, CancellationToken ct)
    {
        if (batch.Count > 0 && !run.Simulation) db.Add(new ScalpTape(run.Id, state.TapeIndex++, Pack(batch)));
        if (!run.Simulation && book.Market == "india" && !paused && !state.Interrupted && state.StopRequestedAt == null &&
            state.Held?.Buy is { } option && state.Position is { } position)
        {
            for (var index = previous; index < state.Events.Count; index++)
            {
                var entry = state.Events[index];
                if (entry.Kind != "entry" || entry.At != position.EntryTime || entry.SignalAt is not { } signalAt ||
                    entry.Stop is not > 0 || now - entry.At > TimeSpan.FromSeconds(3)) continue;
                var contract = option.Contract;
                db.Add(new MarketEdge.Portfolios.Worker.Execution.LiveDecision(Guid.NewGuid(), run.Id, index, signalAt,
                    entry.At, contract.Expiry, contract.Strike, contract.Right, contract.LotSize, entry.Stop.Value));
            }
        }
        await QueueScalpEvents(book, run, state, previous, now, ct);
        run.OpenTrade = state.Position != null;
        run.Points = state.Points;
        run.Realized = state.Net;
        run.Unsettled = state.Unsettled;
        run.Active = !state.Complete;
        if (!run.Simulation && state.StopRequestedAt != null)
            run.Status = state.Finished ? "stopped" : "stopping";
        else
            run.Status = state.Complete ? "completed" : state.Interrupted ? "attention" :
                state.DayLocked || state.Entries >= 5 && !run.OpenTrade ? "locked" : paused ? "paused" : "running";
        run.Error = state.Interrupted && run.Status != "stopped" ? state.LastAlert : null;
        run.LastObservation = batch.LastOrDefault()?.At ?? run.LastObservation;
        run.LeaseUntil = now.AddMinutes(2);
        run.State = state.Save();
        run.Version++;
    }

    public async Task RunScalpAsync(ScalpWork work, IScalpFeed feed, IDataProtectionProvider keys,
        IHttpClientFactory clients, CancellationToken ct)
    {
        ScalpRun? run = null;
        try
        {
            run = await ClaimScalp(work, ct);
            if (run == null) return;
            var book = await ScalpBook(work.Owner, work.PortfolioId, ct);
            var state = ScalpSession.Read(run.State);
            await RunScalpSession(work, book, run, state, feed, keys, clients, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is PortfolioError or HttpRequestException or
            JsonException or CryptographicException or IOException or OperationCanceledException or TimeoutException
            or InvalidTimeZoneException or TimeZoneNotFoundException)
        {
            var reason = e is PortfolioError error ? error.Message : $"Scalping interrupted ({e.GetType().Name}).";
            db.ChangeTracker.Clear();
            if (run == null)
            {
                if (!work.Simulation)
                    await db.Set<ScalpConfiguration>().Where(s => s.PortfolioId == work.PortfolioId)
                        .ExecuteUpdateAsync(x => x.SetProperty(s => s.Problem, reason), ct);
                throw;
            }
            await MutateAsync(work.Owner, work.PortfolioId, null, async (book, now) =>
            {
                var saved = await db.Set<ScalpRun>().SingleOrDefaultAsync(r => r.Id == run.Id &&
                    r.PortfolioId == book.Id && r.LeaseId == run.LeaseId && r.Active, ct);
                if (saved == null) return false;
                if (!work.Simulation && !saved.OpenTrade && await ReadStop(saved, book.Market, ct) is { } requested)
                {
                    await StopFlatSession(book, saved, requested, now, ct);
                    return true;
                }
                var snapshot = ScalpSession.Read(saved.State);
                var from = snapshot.Events.Count;
                var at = work.Simulation ? saved.LastObservation ?? RegularHours(book.Market, saved.Session).Open : now;
                var failure = new Observation(at, Alert: reason,
                    SpotInterrupted: !work.Simulation && book.Market == "india" && snapshot.Open != default);
                snapshot.Step(failure);
                snapshot.Interrupted = true;
                if (!work.Simulation && snapshot.Open != default && snapshot.Events.Count > from)
                {
                    db.Add(new ScalpTape(saved.Id, snapshot.TapeIndex++, Pack([failure])));
                    snapshot.Cursor++;
                    saved.LastObservation = at;
                }
                await QueueScalpEvents(book, saved, snapshot, from, now, ct);
                saved.Error = reason;
                saved.Active = !work.Simulation && (saved.OpenTrade || saved.Session == ExchangeDay(book.Market, now)
                    && now < RegularHours(book.Market, saved.Session).Close);
                saved.Status = saved.Active ? "attention" : "failed";
                saved.LeaseUntil = now.AddSeconds(10);
                saved.State = snapshot.Save();
                saved.Version++;
                return true;
            }, ct);
        }
    }
}
