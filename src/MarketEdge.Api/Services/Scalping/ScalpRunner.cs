using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private async Task RunScalpSession(ScalpWork work, PaperPortfolio book, ScalpRun run, ScalpSession state,
        IScalpFeed feed, IDataProtectionProvider keys, IHttpClientFactory clients, CancellationToken ct)
    {
        MarketHistory? live = null;
        if (work.Simulation)
            state = await PreparePlayback(work, book, run, state, feed, ct);
        else
            (state, live) = await PrepareDaily(work, book, run, state, feed, ct);

        var batch = new List<Observation>();
        var saved = state.Events.Count;
        var nextSave = clock.GetUtcNow();
        async Task Save()
        {
            await Checkpoint(work, run, state, batch, saved, ct);
            saved = state.Events.Count;
            nextSave = clock.GetUtcNow().AddSeconds(10);
        }

        async Task Review(CandidateReview candidate)
        {
            await ReviewScalp(work.Owner, run, state, candidate.Signal, candidate.Observed, keys, clients, ct);
            await Save();
        }

        if (!work.Simulation)
        {
            if (state.BarOnly) state.Interrupted = false;
            var unmonitored = !state.BarOnly && state.Position != null && (!state.Interrupted || !state.DayLocked);
            if (unmonitored || state.Pending != null || state.Reviewing != null)
            {
                var interruption = new Observation(clock.GetUtcNow(), Alert: unmonitored
                    ? "NIFTY monitoring restarted with an open trade. Verify the gap; entries are locked today."
                    : "Interrupted before entry.", SpotInterrupted: unmonitored);
                batch.Add(interruption);
                state.Step(interruption);
                state.Cursor++;
            }
        }
        await Save();
        if (state.Complete) return;
        if (state.Reviewing is { } interrupted) await Review(interrupted);

        // Both feeds pass through this single decision/commit loop. Advance the cursor with
        // the setup before waiting for inference, so recovery never consumes that bar twice.
        var observations = live == null
            ? RecordedObservations(run.Id, state.Cursor, ct)
            : DailyObservations(work, book, run, state, live, feed, Save, ct);
        OptionHistory? option = null;
        string? priceIssue = null;
        await foreach (var input in observations)
        {
            ct.ThrowIfCancellationRequested();
            if (input != null)
            {
                batch.Add(input);
                OptionMinute? premium = null;
                if (run.Simulation && state.BarOnly && book.Market == "india" && input.Bar is { } bar)
                {
                    var entry = state.Pending is { } pending && bar.Start == pending.SignalAt.AddMinutes(1);
                    var held = state.Held?.Contract;
                    if ((entry || held != null) && option == null && priceIssue == null &&
                        feed is IHistoricalOptionFeed prices && run.AccountId is Guid account && run.AccountVersion is Guid version)
                    {
                        var right = held?.Right ?? (state.Pending?.Signal.Direction == 1 ? "CE" : "PE");
                        try
                        {
                            option = await prices.ReadOptionAsync(work.Owner, account, version, run.Session,
                                state.Position?.Entry ?? bar.Open, right, ct);
                            if (held != null && option.Contract != held)
                                throw Conflict("The recorded option contract could not be verified.");
                        }
                        catch (PortfolioError ex)
                        {
                            // Missing premium history cannot cancel or reprice the underlying trade.
                            option = null;
                            priceIssue = ex.Message;
                        }
                    }
                    if (option != null && option.Minutes.TryGetValue(bar.Start, out var minute))
                        premium = new(option.Contract, minute);
                }
                state.Step(input, premium, priceIssue);
                if (!work.Simulation && input.MinuteSource != null)
                    run.Source = QqqSource(input.MinuteSource, state.PullbackRule);
                if (state.Held == null)
                {
                    option = null;
                    priceIssue = null;
                }
                state.Cursor++;
                if (state.Reviewing is { } candidate)
                {
                    await Save();
                    if (state.Reviewing != null) await Review(candidate);
                    if (state.Complete) return;
                }
            }
            if (state.Events.Count > saved || clock.GetUtcNow() >= nextSave || state.Finished ||
                work.Simulation && batch.Count >= 250)
                await Save();
            if (state.Complete) return;
        }
        throw Conflict("Session ended without verified square-off evidence.");
    }

    private async Task<decimal[]> SessionSeed(PaperPortfolio book, ScalpRun run, MarketHistory day, CancellationToken ct)
    {
        var previous = FeedHours.Previous(book.Market, run.Session, config);
        var date = ExchangeDay(book.Market, previous.Open);
        var prior = await db.Set<ScalpRun>().AsNoTracking().Where(r => r.PortfolioId == book.Id &&
            !r.Simulation && r.Session == date && r.Status == "completed" && r.AccountId == run.AccountId)
            .Select(r => r.State).SingleOrDefaultAsync(ct);
        if (prior == null) return day.PriorCloses;
        var seed = ScalpSession.Read(prior).Seed;
        var lastDay = (int)(previous.Close - previous.Open).TotalMinutes / 5;
        // The feed warm-up overlaps earlier sessions already carried by the worker.
        return seed.Length + lastDay >= day.PriorCloses.Length
            ? [.. seed, .. day.PriorCloses.TakeLast(lastDay)] : day.PriorCloses;
    }

    private static string NiftyRulesLabel => FormattableString.Invariant(
        $" | EMA buffer {ScalpSignals.NiftyEmaBuffer} pts | Target: {ScalpSignals.NiftyTargetPoints} pts per trade");

    private static string QqqSource(string provider, ScalpPullbackRule rule) =>
        $"{provider} | 1m bars" + (rule == ScalpPullbackRule.FirstReturn10 ? " | First return" : "");

    private async Task<ScalpSession> PreparePlayback(ScalpWork work, PaperPortfolio book, ScalpRun run, ScalpSession prior,
        IScalpFeed feed, CancellationToken ct)
    {
        var history = db.Set<ScalpTape>().AsNoTracking();
        if (prior.Open == default)
        {
            var original = await db.Set<ScalpRun>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.PortfolioId == book.Id && !r.Simulation && r.Session == run.Session &&
                (r.Status == "completed" || r.Status == "stopped"), ct);
            var capture = original == null ? null : ScalpSession.Read(original.State);
            ScalpSession initial;
            if (original != null && capture is { Finished: true, TapeIndex: > 0 } && capture.Open != default)
            {
                var chunks = await history.Where(x => x.RunId == original.Id).OrderBy(x => x.Sequence).ToListAsync(ct);
                if (chunks.Count != capture.TapeIndex) throw Conflict("Session recording is incomplete.");
                initial = new()
                {
                    Day = run.Session, Market = book.Market, Open = capture.Open, Close = capture.Close, Seed = capture.Seed,
                    Lots = capture.Lots, BarOnly = capture.BarOnly, EmaBuffer = capture.EmaBuffer,
                    PullbackRule = capture.PullbackRule,
                    RemainingReplayRestarts = capture.Events.Count(e => e.Kind == "restart"),
                    TargetRule = capture.TargetRule, QqqLossRate = capture.QqqLossRate, QqqProfitRate = capture.QqqProfitRate,
                    OpeningCash = capture.OpeningCash, Cash = capture.OpeningCash
                };
                run.Source = $"Recorded {original.Source}";
                run.DailyBudget = original.DailyBudget;
                db.AddRange(CopyScalpTape(run.Id, capture, chunks));
            }
            else
            {
                var now = clock.GetUtcNow();
                var hours = FeedHours.For(book.Market, run.Session, config);
                if (now < hours.Close) throw Invalid("Choose a completed exchange session.");
                if (book.Market == "india")
                {
                    var account = await db.BrokerAccounts.AsNoTracking().SingleOrDefaultAsync(b =>
                        b.TenantId == book.TenantId && b.OwnerId == book.OwnerId && b.IsDataDefault &&
                        b.Status == "connected" && b.ExpiresAt > now, ct) ??
                        throw Conflict("Set up or reconnect your default Use for data account in Broker Login.");
                    run.AccountId = account.Id;
                    run.AccountVersion = account.Version;
                }
                var day = await feed.HistoryAsync(work.Owner, book.Market, null, run.Session, now, ct);
                if (day.Open != hours.Open || day.Close != hours.Close || day.PriorCloses.Length < 40)
                    throw Conflict("Invalid session hours or incomplete EMA warm-up.");
                hours.Verify(day.Minutes, hours.Close);
                if (run.AccountId != null && !await db.BrokerAccounts.AnyAsync(b => b.OwnerId == book.OwnerId &&
                    b.TenantId == book.TenantId && b.Id == run.AccountId && b.Version == run.AccountVersion &&
                    b.IsDataDefault && b.Status == "connected" && b.ExpiresAt > clock.GetUtcNow(), ct))
                    throw Conflict("Your default data account changed during the request.");
                decimal? opening = book.Market == "india" ? await InitialCapitalAsync(book, ct) : null;
                initial = new()
                {
                    Day = run.Session, Market = book.Market, Open = hours.Open, Close = hours.Close,
                    Seed = await SessionSeed(book, run, day, ct),
                    EmaBuffer = book.Market == "india" ? ScalpSignals.NiftyEmaBuffer : 0m,
                    PullbackRule = ScalpPullbackRule.FirstReturn10,
                    QqqLossRate = book.Market == "us" ? ScalpSignals.QqqDailyLossRate : null,
                    QqqProfitRate = book.Market == "us" ? ScalpSignals.QqqDailyProfitRate : null,
                    TargetRule = book.Market == "india" ? ScalpTargetRule.Fixed50 : ScalpTargetRule.TwoR,
                    Lots = run.Lots, BarOnly = true, OpeningCash = opening, Cash = opening
                };
                run.Source = $"{day.Source} | 1m candle approximation | configured opening settings";
                run.Source += " | First return" + (book.Market == "india" ? NiftyRulesLabel : "");
                db.Add(new ScalpTape(run.Id, 0, Pack(day.Minutes.Select(b => new Observation(b.Start.AddMinutes(1), b)).ToList())));
            }
            return initial;
        }
        return prior;
    }

    internal static IEnumerable<ScalpTape> CopyScalpTape(Guid runId, ScalpSession capture, IReadOnlyList<ScalpTape> chunks)
    {
        // Older workers saved these interruptions in the timeline but not in the input tape.
        // Insert only the recorded alerts into the simulation copy, never infer prices during a gap.
        var missing = new Queue<ScalpEvent>(capture.Events.Where(e => e.Kind == "alert" &&
            e.Detail is "NIFTY spot stream gap or stale observation."
                or "Spot monitoring interrupted; verify the open trade before new entries."));
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (chunk.Sequence != i) throw Conflict("Session recording is incomplete.");
            var payload = chunk.Payload;
            if (missing.Count > 0)
            {
                var inputs = Unpack(payload);
                if (inputs.Any(input => input.At >= missing.Peek().At))
                {
                    var merged = new List<Observation>(inputs.Length + missing.Count);
                    foreach (var input in inputs)
                    {
                        while (missing.TryPeek(out var alert) && alert.At <= input.At)
                        {
                            merged.Add(new(alert.At, Alert: alert.Detail, SpotInterrupted: true));
                            missing.Dequeue();
                        }
                        merged.Add(input);
                    }
                    payload = Pack(merged);
                }
            }
            yield return new ScalpTape(runId, i, payload);
        }
        if (missing.Count != 0) throw Conflict("Session recording ends before a recorded interruption.");
    }

    private async IAsyncEnumerable<Observation> RecordedObservations(Guid id, int cursor,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var tape = await db.Set<ScalpTape>().AsNoTracking().Where(t => t.RunId == id).OrderBy(t => t.Sequence).ToListAsync(ct);
        var index = 0;
        foreach (var chunk in tape)
        {
            foreach (var input in Unpack(chunk.Payload))
            {
                ct.ThrowIfCancellationRequested();
                if (index++ >= cursor) yield return input;
            }
        }
    }

    private async Task<(ScalpSession, MarketHistory)> PrepareDaily(ScalpWork work, PaperPortfolio book, ScalpRun run,
        ScalpSession state, IScalpFeed feed, CancellationToken ct)
    {
        var hours = FeedHours.For(book.Market, run.Session, config);
        var india = book.Market == "india";
        if (india)
        {
            var account = await db.BrokerAccounts.AsNoTracking().SingleOrDefaultAsync(b => b.Id == run.AccountId &&
                b.OwnerId == book.OwnerId && b.TenantId == book.TenantId && b.Status == "connected" &&
                b.ExpiresAt > clock.GetUtcNow(), ct) ?? throw Conflict("Reconnect the selected India data account.");
            run.AccountVersion = account.Version;
        }
        var first = await feed.HistoryAsync(work.Owner, book.Market, run.AccountId, run.Session, clock.GetUtcNow(), ct);
        if (first.Open != hours.Open || first.Close != hours.Close || first.PriorCloses.Length < 40)
            throw Conflict("Invalid session hours or incomplete EMA warm-up.");
        if (state.Open == default)
        {
            decimal? cash = india ? await CashAsync(book, ct) : null;
            state = new()
            {
                Day = run.Session, Market = book.Market, Open = first.Open, Close = first.Close,
                EmaBuffer = india ? ScalpSignals.NiftyEmaBuffer : 0m,
                PullbackRule = ScalpPullbackRule.FirstReturn10,
                QqqLossRate = india ? null : ScalpSignals.QqqDailyLossRate,
                QqqProfitRate = india ? null : ScalpSignals.QqqDailyProfitRate,
                TargetRule = india ? ScalpTargetRule.Fixed50 : ScalpTargetRule.TwoR,
                Seed = await SessionSeed(book, run, first, ct), Lots = run.Lots, OpeningCash = cash, Cash = cash, BarOnly = !india,
                Events = state.Events, TapeIndex = state.TapeIndex, Cursor = state.Cursor, RestartedAt = state.RestartedAt
            };
            run.Source = india
                ? first.Source + (first.Source == "sahi" ? " | streaming spot (receipt-only freshness)" : " | streaming spot")
                    + " | First return" + NiftyRulesLabel
                : QqqSource(first.Source, state.PullbackRule);
        }

        return (state, first);
    }

    private async IAsyncEnumerable<Observation?> DailyObservations(ScalpWork work, PaperPortfolio book,
        ScalpRun run, ScalpSession state, MarketHistory first, IScalpFeed feed, Func<Task> flush,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var india = book.Market == "india";
        foreach (var bar in first.Minutes.Skip(state.Bars.Count))
            yield return new(clock.GetUtcNow(), bar, Scan: false, MinuteSource: india ? null : first.Source);
        if (clock.GetUtcNow() >= state.Close)
            throw Conflict("Missing square-off evidence. Reconcile the open position.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ticks = Channel.CreateBounded<SpotTick>(1024);
        async Task Receive()
        {
            if (!india) return;
            await foreach (var item in feed.StreamAsync(work.Owner, run.AccountId!.Value, run.Session,
                () => state.Held?.Contract, stop.Token))
                await ticks.Writer.WriteAsync(item, stop.Token);
        }
        var receive = Receive();
        Task<MarketHistory>? fetching = null;
        var nextRead = clock.GetUtcNow();
        var nextControl = nextRead;
        var connectedAt = nextRead;
        var historyDelayed = false;
        Observation SpotGap(DateTimeOffset at) => new(at, SpotInterrupted: true, Alert: state.Position == null
            ? ScalpSession.StaleSpot
            : "NIFTY feed stale during an open trade. Verify protection; entries are locked today.");
        try
        {
            while (!state.Finished)
            {
                ct.ThrowIfCancellationRequested();
                var now = clock.GetUtcNow();
                if (now >= state.Close.AddMinutes(1)) throw Conflict("No verified square-off observation.");
                if (state.StopRequestedAt == null && now >= nextControl)
                {
                    nextControl = now.AddSeconds(2);
                    if (await ReadStop(run, book.Market, ct) is { } requested)
                        yield return new(now, StopRequestedAt: requested);
                }
                while (ticks.Reader.TryRead(out var tick))
                {
                    if (tick.ReceivedAt < state.Open || tick.ReceivedAt >= state.Close) continue;
                    if (state.StopRequestedAt != null && !PaperOption.Fresh(clock.GetUtcNow(), tick.ReceivedAt, tick.ExchangeAt))
                        continue;
                    // A gap can begin and end while an entry review is awaiting its response.
                    if (!state.Interrupted && state.LastTickAt is { } last && tick.ReceivedAt - last > QuoteBook.MaxAge)
                        yield return SpotGap(tick.ReceivedAt);
                    if (state.Pending is { } review && tick.ReceivedAt >= review.AnswerAt &&
                        !PaperOption.Fresh(clock.GetUtcNow(), tick.ReceivedAt, tick.ExchangeAt))
                        yield return new(now, Alert: "Stale post-approval spot update. Entry skipped.");
                    yield return new(tick.ReceivedAt, Tick: tick, Scan: run.Status != "paused" && state.StopRequestedAt == null);
                }
                if (india && receive.IsCompleted && !ticks.Reader.TryPeek(out _))
                {
                    // Commit the last good observations before handing off to job recovery.
                    await flush();
                    await receive;
                    throw Conflict("India spot stream closed.");
                }
                // Allow time for the initial master download and subscription, never for an active position.
                var stale = india && (state.LastTickAt is { } lastTick
                    ? now - lastTick > QuoteBook.MaxAge
                    : now - connectedAt > TimeSpan.FromSeconds(15));
                if (stale && !state.Interrupted)
                    yield return SpotGap(now);
                var due = state.Open.AddMinutes(state.Bars.Count + 1);
                // QQQ providers can still be publishing the completed minute at the boundary.
                if (fetching == null && now >= nextRead && now >= (india ? due : due.AddSeconds(2)))
                    fetching = feed.HistoryAsync(work.Owner, book.Market, run.AccountId, run.Session, now, stop.Token);
                if (fetching is { IsCompleted: true })
                {
                    var completed = fetching;
                    fetching = null;
                    nextRead = now.AddSeconds(india ? 2 : 5);
                    MarketHistory? latest = null;
                    try { latest = await completed; }
                    catch (PortfolioError ex) when (!india && ex.Status is 409 or 503 && now < due.AddSeconds(30))
                    {
                        // Retry inside the existing entry window without restarting or emitting a feed alert.
                        continue;
                    }
                    catch (PortfolioError ex) when (india && ex.Status is 409 or 503)
                    {
                        // A minute-history outage must not interrupt a healthy protective spot stream.
                        historyDelayed = true;
                    }
                    if (latest == null)
                    {
                        yield return new(now, Alert: "Minute history unavailable. Spot protection remains active.");
                        continue;
                    }
                    if (latest.Minutes.Length <= state.Bars.Count && now > due.AddSeconds(30))
                        yield return new(now, Alert: "Minute data delayed; entries paused.");
                    if (historyDelayed && latest.Minutes.Length > state.Bars.Count)
                    {
                        historyDelayed = false;
                        if (!state.Interrupted) state.LastAlert = null;
                    }
                    foreach (var bar in latest.Minutes.Skip(state.Bars.Count))
                    {
                        var end = bar.Start.AddMinutes(1);
                        var scan = run.Status != "paused" && state.StopRequestedAt == null && !stale &&
                            end > run.CreatedAt && now <= end.AddSeconds(30) &&
                            (!india || state.LastTickAt != null) && now < state.SquareOff;
                        yield return new(now, bar, Scan: scan, MinuteSource: india ? null : latest.Source);
                    }
                }
                yield return null; // Allow the worker to renew its lease even on a quiet feed.
                await Task.Delay(TimeSpan.FromMilliseconds(india ? 50 : 500), clock, ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(receive, fetching ?? Task.CompletedTask); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
