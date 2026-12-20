using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private sealed record ReviewBar(string Ticker, DateOnly Date, decimal? Open, decimal? High,
        decimal? Low, decimal? Close, long? Volume);
    private sealed record PendingReview(Guid WatchItemId, string Ticker, int Rank, int? ReviewPriority,
        decimal Trigger, decimal MaxEntry, decimal Stop, int MaxQuantity, DateOnly FirstSession,
        DateOnly? LastSession, string ReviewState, PortfolioEntryThesis? EntryThesis, bool EvidenceAvailable,
        DateOnly? CompletedBarSession, decimal? CompletedClose, object?[][] DailyCandles, object? Candidate);
    private sealed record NightlyInput(PlanningInput Planning, PendingReview[] Pending, string Snapshot);

    private static bool ValidReviewBar(ReviewBar bar) =>
        bar.Open > 0 && bar.Low > 0 && bar.High >= bar.Low && bar.Close > 0
        && bar.High >= bar.Open && bar.High >= bar.Close && bar.Low <= bar.Open && bar.Low <= bar.Close
        && bar.Volume >= 0;

    private void RequireNightlyActor(PaperPortfolio row, PortfolioActor actor)
    {
        if (!ExplicitRun(actor, row) || actor.WatchlistRunId is null || actor.WatchlistRunId == Guid.Empty
            || actor.ScheduleJobId is not null || actor.NativeScheduleVersion is not null)
            throw Missing();
    }

    private async Task<(PaperPortfolio Row, NightlyInput Review, DateTimeOffset Now)> ReadNightlyInputAsync(
        PortfolioActor actor, Guid id, SwingPortfolioContextService source, CancellationToken ct)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.TenantId == actor.TenantId && p.Id == id, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "plan", ct, interactiveWatchlist: true);
        var now = clock.GetUtcNow();
        return (row, await NightlyInputAsync(row, actor, source, now, ct), now);
    }

    private async Task<NightlyInput> NightlyInputAsync(PaperPortfolio row, PortfolioActor actor,
        SwingPortfolioContextService source, DateTimeOffset now, CancellationToken ct)
    {
        RequireNightlyActor(row, actor);
        var input = await PlanningInputAsync(row, source, now, ct, null, budgeted: true, caller: actor);
        if (input.Evidence.IsIntraday || input.Previous.Close > now
            || actor.Worker is { } claim && input.Next.Date != claim.Session)
            throw Conflict("Watchlist review requires completed-session evidence.");
        var items = await ActiveItems(row, input.Next.Date, now).AsNoTracking()
            .OrderBy(i => i.Ticker).ToArrayAsync(ct);
        if (items.Length > MaxWatchlist)
            throw Conflict("The pending watchlist exceeds the complete review limit. Review all items; do not truncate.");
        var ids = items.Select(i => i.Id).ToArray();
        var theses = await db.Set<SwingEntryThesis>().AsNoTracking()
            .Where(t => t.PortfolioId == row.Id && ids.Contains(t.WatchItemId)).ToDictionaryAsync(t => t.WatchItemId, ct);
        var symbols = items.Select(i => i.Ticker).ToArray();
        var bars = row.Market == "india"
            ? await ReviewBarsAsync(row, db.IndianBars1D, symbols, input.Previous.Date, now, ct)
            : await ReviewBarsAsync(row, db.USBars1D, symbols, input.Previous.Date, now, ct);
        var byTicker = bars.ToLookup(b => b.Ticker, StringComparer.Ordinal);
        var candidates = input.Evidence.Candidates.ToDictionary(c => c.Ticker, StringComparer.Ordinal);
        var pending = items.Select(item =>
        {
            var history = byTicker[item.Ticker].OrderByDescending(b => b.Date).Take(20).Reverse().ToArray();
            var latest = history.LastOrDefault();
            var thesis = theses.GetValueOrDefault(item.Id);
            var available = thesis != null && history.Length >= 5 && latest?.Date == input.Previous.Date
                && history.All(ValidReviewBar);
            var latestValid = latest is not null && ValidReviewBar(latest) ? latest : null;
            return new PendingReview(item.Id, item.Ticker, item.Rank, item.ReviewPriority, item.Trigger,
                item.MaxEntry, item.Stop, item.MaxQuantity, item.FirstSession, item.LastSession, item.ReviewState,
                thesis is null ? null : new(thesis.Setup, thesis.Confirmation, thesis.Invalidation, thesis.PriorityRationale),
                available, latestValid?.Date, latestValid?.Close,
                history.Where(ValidReviewBar)
                    .Select(b => new object?[] { b.Date, b.Open, b.High, b.Low, b.Close, b.Volume }).ToArray(),
                candidates.TryGetValue(item.Ticker, out var candidate) ? new
                {
                    candidate.Stage2, candidate.ScannerMatches, candidate.Fundamental, candidate.MissingEvidence,
                    candidate.ConfirmedSwingLows,
                    MovingAverages = new { candidate.Sma10, candidate.Sma20, candidate.Sma50, candidate.Sma200,
                        candidate.Ema10, candidate.Ema10AsOf, candidate.CloseVsEma10Pct }
                } : null);
        }).ToArray();
        var snapshot = Digest(JsonSerializer.Serialize(new
        {
            Contract = "nightly-review/v1", actor.WatchlistRunId, Planning = input.Snapshot(row.Revision, null), Pending = pending
        }, PlanningJson));
        return new(input, pending, snapshot);
    }

    private Task<List<ReviewBar>> ReviewBarsAsync<T>(PaperPortfolio row, IQueryable<T> bars, string[] tickers,
        DateOnly asOf, DateTimeOffset now, CancellationToken ct) where T : Bar1DBase =>
        (from b in bars.AsNoTracking()
         join s in Openings(row, now) on b.BarDate equals s.Date
         where tickers.Contains(b.Ticker) && b.BarDate <= asOf && b.BarDate >= asOf.AddDays(-120)
             && s.Close <= now
         select new ReviewBar(b.Ticker, b.BarDate, b.Open, b.High, b.Low, b.Close, b.Volume)).ToListAsync(ct);

    public async Task<object> NightlyReviewScreenAsync(PortfolioActor actor, Guid id,
        SwingPortfolioContextService source, CancellationToken ct)
    {
        var (row, review, _) = await ReadNightlyInputAsync(actor, id, source, ct);
        var screen = await EligibleScreenAsync(row, review.Planning, review.Snapshot, null, ct);
        return new
        {
            screen.SchemaVersion, screen.PortfolioId, screen.Market, screen.SnapshotId, screen.TargetSession,
            screen.Session, screen.PrerequisitesReady, screen.EligibleCount, screen.Candidates, screen.PortfolioBrief,
            PendingCount = review.Pending.Length
        };
    }

    public Task<WatchlistBudgetPermit> ReserveNightlyReviewAsync(PortfolioActor actor, Guid id,
        WatchlistBudgetRequest request, SwingPortfolioContextService source, CancellationToken ct) =>
        MutateAsync<WatchlistBudgetPermit>(actor, id, "plan", async (row, now) =>
        {
            var review = await NightlyInputAsync(row, actor, source, now, ct);
            if (request.TargetSession != review.Planning.Next.Date || request.SnapshotId != review.Snapshot)
                throw Conflict("Nightly review snapshot changed. No inference authorized.");
            if (review.Pending.Length == 0 && review.Planning.Shortlist.AvailableCount == 0)
                throw Conflict("An empty review needs no model budget.");
            if (await db.Set<PortfolioActivity>().AnyAsync(a => a.Id == actor.WatchlistRunId, ct)
                || await db.Set<WatchlistReviewRun>().AnyAsync(r => r.Id == actor.WatchlistRunId, ct))
                throw Conflict("This nightly invocation was already admitted. No paid retry.");
            var limit = actor.Worker is null ? 150_000 : await ReserveWorkerBudgetAsync(actor, row, ct);
            db.Add(new PortfolioActivity(actor.WatchlistRunId!.Value, id, actor.PrincipalId,
                "watchlist_review_started", review.Snapshot, now));
            return new(id, review.Snapshot, request.TargetSession, true, limit);
        }, ct, interactiveWatchlist: true);

    private async Task RequireNightlyReservationAsync(PortfolioActor actor, PaperPortfolio row, NightlyInput review,
        string? snapshot, CancellationToken ct)
    {
        if (snapshot != review.Snapshot) throw Conflict("Nightly review snapshot or portfolio changed.");
        if ((review.Pending.Length != 0 || review.Planning.Shortlist.AvailableCount != 0)
            && !await db.Set<PortfolioActivity>().AsNoTracking().AnyAsync(a => a.Id == actor.WatchlistRunId
                && a.PortfolioId == row.Id && a.ActorId == actor.PrincipalId
                && a.Kind == "watchlist_review_started" && a.Detail == snapshot, ct))
            throw Conflict("A matching nightly model budget reservation is required.");
    }

    public async Task<object> NightlyReviewContextAsync(PortfolioActor actor, Guid id, PlanningFinalistsRequest request,
        SwingPortfolioContextService source, CancellationToken ct)
    {
        var (row, review, now) = await ReadNightlyInputAsync(actor, id, source, ct);
        await RequireNightlyReservationAsync(actor, row, review, request.SnapshotId, ct);
        var input = review.Planning;
        var candidates = ScopeFinalists(input.Shortlist.Candidates, request.Tickers ?? throw Invalid("Expected finalists."));
        var summary = await SummaryAsync(row, ct);
        var holdings = await PlanningHoldingsAsync(row, input.Previous, now, ct);
        var theses = await PositionThesesAsync(row, holdings.Select(h => h.Position), ct);
        return new
        {
            SchemaVersion = "marketedge.swing-shadow.v1", SnapshotId = review.Snapshot, PortfolioId = id, row.Market,
            TargetSession = input.Next.Date, AsOfSession = input.Previous.Date,
            Session = input.Next.VerifiedAt == default ? null : new { input.Next.Date, input.Next.Open, input.Next.Close },
            PrerequisitesReady = true,
            summary.Cash, PlanningEquity = summary.Equity,
            PlanningRegime = (await ResolveRegimeAsync(row, input.Next, now, ct)).Label,
            MaxSelected = MaxWatchlist, MaxPromptBytes, CostPerSharePerSide = 0m,
            MaxOpenSwingPositions = SwingRotationPolicy.MaxOpenPositions, ClosedPositionContext = Array.Empty<object>(),
            SkillPrompt = $"Portfolio preferences: {CurrentPlanningPreferences(input.Profile.Instructions)}"
                + "\nReview every pending setup using completed evidence; do not change its original terms, thesis or expiry."
                + "\nGlobally rank retained executable ideas and new picks. Missing review evidence blocks entry; it does not delete a setup."
                + "\nNew entries retain the 2% equity risk cap and simulated 0.1% fee per side.",
            Positions = holdings.Select(h => new
            {
                h.Position.Ticker, h.Position.Quantity, h.Position.Entry, h.Position.InitialStop, h.Position.CurrentStop,
                CompletedSma10 = input.Evidence.Sma10ByTicker.GetValueOrDefault(h.Position.Ticker),
                h.Position.Id, h.Position.OpenedAt, h.CompletedSessions, h.Position.LastPrice, h.Position.MarkAt,
                EntryThesis = theses.GetValueOrDefault(h.Position.Id)?.EntryThesis, h.RotationReviewEligible
            }),
            Candidates = request.Tickers!.Select(t => PlanningCandidateRow(input.Evidence, candidates[t])).ToArray(),
            Pending = review.Pending
        };
    }

    public Task<WatchlistReviewResult> SubmitNightlyReviewAsync(PortfolioActor actor, Guid id, SubmitWatchlistReview request,
        SwingPortfolioContextService source, CancellationToken ct) =>
        MutateAsync<WatchlistReviewResult>(actor, id, "plan", async (row, now) =>
        {
            RequireNightlyActor(row, actor);
            var hash = Digest(JsonSerializer.Serialize(request, PlanningJson));
            var replay = await db.Set<WatchlistReviewRun>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.Id == actor.WatchlistRunId, ct);
            if (replay != null)
            {
                if (replay.PortfolioId != id || replay.PrincipalId != actor.PrincipalId || replay.RequestHash != hash)
                    throw Conflict("Nightly invocation belongs to a different completed review.");
                return JsonSerializer.Deserialize<WatchlistReviewResult>(replay.ResultJson, PlanningJson)
                    ?? throw new InvalidOperationException("Invalid stored nightly review receipt.");
            }
            var review = await NightlyInputAsync(row, actor, source, now, ct);
            await RequireNightlyReservationAsync(actor, row, review, request.SnapshotId, ct);
            var input = review.Planning;
            var selection = request.Selection ?? throw Invalid("A complete review selection is required.");
            if (selection.SnapshotId != request.SnapshotId || selection.PortfolioId != id
                || selection.TargetSession != input.Next.Date || selection.Watchlist is null
                || selection.Reviews is null || selection.Priority is null)
                throw Invalid("Review identity, target session or selection is invalid.");
            var eligible = ScopeFinalists(input.Shortlist.Candidates, request.Tickers ?? throw Invalid("Expected finalists."));
            if (request.ShortlistedTickers is { } shortlist)
            {
                ValidateFinalistTickers(shortlist);
                if (shortlist.Any(t => !input.Shortlist.Candidates.ContainsKey(t))
                    || request.Tickers.Count > shortlist.Count
                    || !request.Tickers.SequenceEqual(shortlist.Take(request.Tickers.Count), StringComparer.Ordinal))
                    throw Invalid("Reviewed finalists must be the ordered prefix of the complete eligible AI shortlist.");
            }
            var decisions = ValidateNightlyDecisions(review.Pending, selection.Reviews);
            var holdings = await PlanningHoldingsAsync(row, input.Previous, now, ct);
            var held = holdings.Select(h => h.Position.Ticker).ToHashSet(StringComparer.Ordinal);
            var picks = new List<(PortfolioPick Pick, SwingPortfolioCandidate Candidate, decimal Stop)>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pick in selection.Watchlist)
            {
                if (pick?.Ticker is not { } ticker || !distinct.Add(ticker) || held.Contains(ticker)
                    || !eligible.TryGetValue(ticker, out var candidate))
                    throw Invalid("A new review pick is duplicate, held or outside the reviewed finalists.");
                var stop = ValidatePickTerms(pick, candidate);
                if (candidate.CompletedBarSession != input.Previous.Date || candidate.CompletedClose <= stop)
                    throw Invalid("A new pick requires the latest completed close above its confirmed stop.");
                picks.Add((ValidatePickThesis(pick, picks.Count + 1, holdings), candidate, stop));
            }
            if (review.Pending.Length - decisions.Values.Count(d => d.Decision == "retire") + picks.Count > MaxWatchlist)
                throw Invalid("Retained and new pending setups exceed watchlist capacity.");
            var actionable = decisions.Values.Where(d => d.Decision is "keep" or "wait_for_retest")
                .Select(d => d.Ticker).Concat(distinct).ToHashSet(StringComparer.Ordinal);
            if (selection.Priority.Count != actionable.Count || selection.Priority.Distinct(StringComparer.Ordinal).Count() != actionable.Count
                || !actionable.SetEquals(selection.Priority))
                throw Invalid("Priority must include every retained actionable and new ticker exactly once.");
            if (picks.Any(p => p.Pick.Replacement != null && selection.Priority.FirstOrDefault() != p.Pick.Ticker))
                throw Invalid("Only global priority one may nominate a replacement.");

            var plan = await db.Set<PortfolioPlan>().SingleOrDefaultAsync(p => p.PortfolioId == id && p.Active, ct);
            if (actor.Worker is { Attempt: > 0 } || plan is null || plan.TargetSession != input.Next.Date || plan.AsOfSession != input.Previous.Date
                || plan.ProfileVersion != row.ProfileVersion)
            {
                if (plan != null) plan.Active = false;
                await db.SaveChangesAsync(ct);
                plan = new()
                {
                    Id = Guid.NewGuid(), PortfolioId = id, TargetSession = input.Next.Date,
                    AsOfSession = input.Previous.Date, SnapshotId = input.StorageKey(row.Revision),
                    SourceDigest = input.Evidence.SourceDigest!, ProfileVersion = row.ProfileVersion, At = now, Active = true
                };
                db.Add(plan);
            }
            var items = await db.Set<PortfolioWatchItem>().Where(i => i.PortfolioId == id && i.Status == "active").ToListAsync(ct);
            var priority = selection.Priority.Select((ticker, index) => (ticker, rank: index + 1))
                .ToDictionary(x => x.ticker, x => x.rank, StringComparer.Ordinal);
            foreach (var item in items.Where(i => decisions.ContainsKey(i.Id)))
            {
                var decision = decisions[item.Id];
                item.ReviewState = decision.Decision;
                item.ReviewReason = decision.Reason;
                item.ReviewPriority = priority.TryGetValue(item.Ticker, out var rank) ? rank : null;
                item.ReviewedForSession = input.Next.Date;
                item.ReviewedAt = now;
                if (decision.Decision == "retire") item.Status = "omitted";
                Event(row, actor, "watchlist_review_decision", $"{item.Ticker}: {decision.Decision}. {decision.Reason}", now);
            }
            var lastRank = Math.Max(items.Select(i => i.Rank).DefaultIfEmpty().Max(),
                await db.Set<PortfolioPlanSelection>().Where(s => s.PortfolioId == id && s.PlanId == plan.Id)
                    .Select(s => (int?)s.Rank).MaxAsync(ct) ?? 0);
            foreach (var (pick, candidate, stop) in picks)
            {
                if (await db.Set<PortfolioPlanSelection>().AnyAsync(s => s.PortfolioId == id
                    && s.PlanId == plan.Id && s.Ticker == pick.Ticker, ct))
                    throw Conflict("This setup already belongs to the accepted plan.");
                StageWatchPick(plan, pick, ++lastRank, stop, SetupKey(candidate), input.LastSession);
                var staged = db.ChangeTracker.Entries<PortfolioWatchItem>().Single(e => e.State == EntityState.Added
                    && e.Entity.PortfolioId == id && e.Entity.Ticker == pick.Ticker).Entity;
                staged.ReviewPriority = priority[staged.Ticker];
                staged.ReviewState = candidate.CompletedClose > staged.MaxEntry ? "wait_for_retest" : "keep";
                staged.ReviewReason = pick.EntryThesis!.PriorityRationale;
                staged.ReviewedForSession = input.Next.Date;
                staged.ReviewedAt = now;
            }
            var finished = clock.GetUtcNow();
            if (finished < now || finished >= input.ValidUntil)
                throw Conflict("Nightly review window elapsed before publication.");
            row.LastRunAt = now;
            Bump(row);
            string[] WithDecision(string decision) => selection.Reviews.Where(d => d.Decision == decision).Select(d => d.Ticker).ToArray();
            var result = new WatchlistReviewResult("reviewed", plan.Id, id, input.Next.Date, row.Revision, review.Pending.Length,
                picks.Select(p => p.Pick.Ticker!).ToArray(), WithDecision("keep"), WithDecision("wait_for_retest"),
                WithDecision("suspend"), WithDecision("retire"), WithDecision("review_unavailable"), selection.Priority)
            {
                RunSummary = request.ShortlistedTickers is null ? null : new(input.Shortlist.AvailableCount,
                    request.ShortlistedTickers.ToArray(), picks.Select(p => p.Pick.Ticker!).ToArray()),
                ReviewedTickers = request.ShortlistedTickers is null ? null : request.Tickers.ToArray()
            };
            db.Add(new WatchlistReviewRun(actor.WatchlistRunId!.Value, id, actor.PrincipalId, plan.Id,
                input.Next.Date, review.Snapshot, hash, now, JsonSerializer.Serialize(selection.Reviews, PlanningJson),
                JsonSerializer.Serialize(result, PlanningJson)));
            var awaitingOpen = input.Next.VerifiedAt == default;
            Event(row, actor, "watchlist_review_completed", ReviewSummary(result, awaitingOpen), now);
            if (actor.Worker is not null)
            {
                await db.SaveChangesAsync(ct);
                await AuthorizeAsync(row, actor, "plan", ct);
                await EnqueueWorkerReviewAsync(row, result, actor.WatchlistRunId.Value, awaitingOpen, now, ct);
                await AuthorizeAsync(row, actor, "plan", ct);
                await CompleteWorkerJobAsync(actor.Worker, clock.GetUtcNow(), ct);
            }
            return result;
        }, ct, interactiveWatchlist: true);

    private static Dictionary<Guid, WatchlistReviewDecision> ValidateNightlyDecisions(PendingReview[] pending,
        IReadOnlyList<WatchlistReviewDecision> decisions)
    {
        if (decisions.Count != pending.Length) throw Invalid("Every pending setup needs exactly one review.");
        var expected = pending.ToDictionary(p => p.WatchItemId);
        var result = new Dictionary<Guid, WatchlistReviewDecision>();
        foreach (var decision in decisions)
        {
            if (decision is null || !expected.TryGetValue(decision.WatchItemId, out var item) || item.Ticker != decision.Ticker
                || !result.TryAdd(decision.WatchItemId, decision)
                || decision.Decision is not ("keep" or "wait_for_retest" or "suspend" or "retire" or "review_unavailable"))
                throw Invalid("Review contains an unknown, duplicate or unsupported pending setup.");
            var reason = Text(decision.Reason, 400, "review.reason");
            if (!item.EvidenceAvailable && decision.Decision != "review_unavailable")
                throw Invalid("Missing review evidence cannot authorize entry or retire a setup.");
            if (item.EvidenceAvailable && (decision.Decision is "keep" or "wait_for_retest")
                && (item.CompletedClose <= item.Stop || decision.Decision == "keep" && item.CompletedClose > item.MaxEntry))
                throw Invalid("Completed evidence does not support retaining this entry state.");
            if (decision.Decision == "wait_for_retest" && item.CompletedClose <= item.MaxEntry)
                throw Invalid("Waiting for retest requires a completed close above the entry ceiling.");
            result[decision.WatchItemId] = decision with { Reason = reason };
        }
        return result;
    }

    internal static string ReviewSummary(WatchlistReviewResult result, bool awaitingOpen = false) =>
        $"Nightly review for {(awaitingOpen ? "next trading day" : result.TargetSession.ToString("yyyy-MM-dd"))}: reviewed {result.ReviewedCount}; "
        + $"retained {result.Retained.Count}; waiting for retest {result.Waiting.Count}; suspended {result.Suspended.Count}; "
        + $"retired {result.Retired.Count}; review unavailable {result.Unavailable.Count}; added {result.Added.Count}.";
}
