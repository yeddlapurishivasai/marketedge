using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.ML.Tokenizers;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private const int CandidateLimit = 150;
    private const int MaxWatchlist = 30;
    private const int CandidateTokenBudget = 18_000;
    private const int CandidateByteBudget = 350_000;
    private const int MaxPromptBytes = 500_000;
    private const string LegacyDefaultPreferences = "Use the Long Swing planner skill. Select only qualified Stage 2 setups from the certified session snapshot. Favor clear entries and confirmed swing-low stops; return no entries when no setup qualifies.";
    private static readonly JsonSerializerOptions PlanningJson = new(JsonSerializerDefaults.Web)
        { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Lazy<TiktokenTokenizer> PlanningTokenizer = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    private sealed record PlanningInput(
        PortfolioExchangeSession Previous, PortfolioExchangeSession Next, PortfolioProfile Profile,
        SwingPortfolioContextResult Evidence, string MaterialKey, DateOnly LastSession,
        PlanningShortlist Shortlist, DateTimeOffset ValidUntil)
    {
        // Keep run identity independent of the optimistic write fence. Store both in the
        // existing column; callers only receive the opaque digest of their observed context.
        public string StorageKey(int revision) => FormattableString.Invariant(
            $"w3:{(Evidence.IsIntraday ? "p" : "f")}:{MaterialKey}:{revision}");
        public string Snapshot(int revision, DateOnly? scheduledSession) => Digest(StorageKey(revision)
            + (scheduledSession is { } day ? FormattableString.Invariant($":scheduled:{day:yyyy-MM-dd}") : ""));
    }

    internal sealed record PlanningShortlist(
        IReadOnlyDictionary<string, SwingPortfolioCandidate> Candidates,
        IReadOnlyList<object> Rows, int AvailableCount);

    private static string CurrentPlanningPreferences(string instructions) => instructions == LegacyDefaultPreferences
        ? "Favor clear entries and confirmed swing-low stops; return no entries when no setup qualifies."
        : instructions;

    public async Task<object> PlanningContextAsync(PortfolioActor actor, Guid id, SwingPortfolioContextService source,
        CancellationToken ct, DateOnly? scheduledSession = null)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "plan", ct);
        var now = clock.GetUtcNow();
        var input = await PlanningInputAsync(row, source, now, ct, scheduledSession);
        var snapshotId = input.Snapshot(row.Revision, scheduledSession);
        var session = new { input.Next.Date, input.Next.Open, input.Next.Close };
        if (await AcceptedPlanAsync(row, input, ct) is { } accepted)
        {
            var receipt = await ReplayAsync(row, accepted, ct);
            return new
            {
                SchemaVersion = "marketedge.swing-shadow.v1", SnapshotId = snapshotId, PortfolioId = id,
                row.Market, Session = session, PrerequisitesReady = true, AcceptedPlan = receipt
            };
        }
        var summary = await SummaryAsync(row, ct);
        var open = await PlanningHoldingsAsync(row, input.Previous, now, ct);
        var positionTheses = await PositionThesesAsync(row, open.Select(h => h.Position), ct);
        var waiting = db.Set<PortfolioWatchItem>().Where(x => x.PortfolioId == id && x.Status == "active");
        var recent = await SwingPositions(row).AsNoTracking().Where(x => x.Status == "closed"
            && !waiting.Any(w => w.Ticker == x.Ticker))
            .OrderByDescending(x => x.ClosedAt).Take(20)
            .Select(x => new { x.Ticker, x.RealizedPnl, x.ClosedAt }).ToListAsync(ct);
        var eligible = input.Shortlist.Candidates;
        var dataNote = input.Evidence.IsIntraday
            ? "The current session is open; its candle is provisional."
            : "Use the available session data and do not assume complete coverage.";
        return new
        {
            SchemaVersion = "marketedge.swing-shadow.v1", SnapshotId = snapshotId, PortfolioId = id, row.Market,
            AsOfSession = input.Previous.Date, Session = session,
            summary.Cash, PlanningEquity = summary.Equity,
            PlanningRegime = (await ResolveRegimeAsync(row, input.Next, clock.GetUtcNow(), ct)).Label,
            CostPerSharePerSide = 0m,
            PrerequisitesReady = true,
            SkillPrompt = $"Portfolio preferences: {CurrentPlanningPreferences(input.Profile.Instructions)}"
                + $"\nNo session certification is required. {dataNote}"
                + $"\nMarketEdge shortlisted {eligible.Count} of {input.Shortlist.AvailableCount} available candidates for the model. Review only the supplied rows."
                + "\nMarketEdge recomputes 2% risk and uses a simulated 0.1% fee per side. maxQuantity is an upper bound only.",
            MaxSelected = MaxWatchlist, MaxPromptBytes,
            MaxOpenSwingPositions = SwingRotationPolicy.MaxOpenPositions,
            Positions = open.Select(h => new
            {
                h.Position.Ticker, h.Position.Quantity, h.Position.Entry, h.Position.InitialStop, h.Position.CurrentStop,
                CompletedSma10 = input.Evidence.Sma10ByTicker.GetValueOrDefault(h.Position.Ticker),
                h.Position.Id, h.Position.OpenedAt, h.CompletedSessions, h.Position.LastPrice, h.Position.MarkAt,
                EntryThesis = positionTheses.GetValueOrDefault(h.Position.Id)?.EntryThesis, h.RotationReviewEligible
            }),
            CurrentWatchlist = new Dictionary<string, object>(),
            ClosedPositionContext = recent,
            Candidates = input.Shortlist.Rows
        };
    }

    public Task<PortfolioPlanResult> SubmitPlanAsync(PortfolioActor actor, Guid id, PortfolioSelectionRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession = null,
        IReadOnlyList<string>? finalistTickers = null) =>
        MutateAsync<PortfolioPlanResult>(actor, id, "plan", async (row, now) =>
        {
            if (request.PortfolioId != id || request.Watchlist is null or { Count: > MaxWatchlist })
                throw Invalid("Invalid portfolio or watchlist size.");
            var input = await PlanningInputAsync(row, source, now, ct, scheduledSession, budgeted: finalistTickers is not null,
                caller: finalistTickers is null ? null : actor);
            if (request.TargetSession != input.Next.Date)
                throw Conflict("The requested target session is no longer the next verified session.");
            var snapshot = input.Snapshot(row.Revision, scheduledSession);
            var accepted = await AcceptedPlanAsync(row, input, ct);
            // Two callers can both reach the model. Only the exact winning context may cross
            // its own publication bump; a removal, settings edit, etc. requires a fresh context.
            if (request.SnapshotId != snapshot && !(accepted is not null
                && accepted.SnapshotId == input.StorageKey(row.Revision - 1)
                && request.SnapshotId == input.Snapshot(row.Revision - 1, scheduledSession)))
                throw Conflict("Candidate snapshot or portfolio revision changed.");
            if (accepted is not null) return await ReplayAsync(row, accepted, ct);
            if (finalistTickers is not null)
                await RequireScreenReservationAsync(actor, row, input, snapshot, ct);

            var plan = new PortfolioPlan
            {
                Id = Guid.NewGuid(), PortfolioId = id, TargetSession = input.Next.Date, AsOfSession = input.Previous.Date,
                SnapshotId = input.StorageKey(row.Revision), SourceDigest = input.Evidence.SourceDigest!, ProfileVersion = input.Profile.Version,
                At = now, Active = true
            };
            var eligible = finalistTickers is null ? input.Shortlist.Candidates
                : ScopeFinalists(input.Shortlist.Candidates, finalistTickers);
            var tickers = new HashSet<string>(StringComparer.Ordinal);
            var holdings = await PlanningHoldingsAsync(row, input.Previous, now, ct);
            var held = holdings.Select(h => h.Position.Ticker).ToHashSet(StringComparer.Ordinal);
            var blocked = await BlockedPlanningTickersAsync(row, input.Evidence, input.Next.Date, ct);
            var picks = new List<(PortfolioPick Pick, SwingPortfolioCandidate Candidate, decimal Stop)>();
            foreach (var pick in request.Watchlist)
            {
                if (pick?.Ticker is { } ticker && blocked.Contains(ticker))
                    throw Conflict($"{ticker} is held, waiting, or already used for this setup.");
                if (pick is null || !ValidTicker(pick.Ticker) || !tickers.Add(pick.Ticker!) || held.Contains(pick.Ticker!)
                    || !eligible.TryGetValue(pick.Ticker!, out var candidate))
                    throw Invalid("A pick is duplicate or ineligible.");
                var stop = ValidatePickTerms(pick, candidate);
                picks.Add((ValidatePickThesis(pick, picks.Count + 1, holdings), candidate, stop));
            }

            var publishedAt = clock.GetUtcNow();
            if (publishedAt < now || publishedAt >= input.ValidUntil) throw Conflict("Planning window elapsed before publication.");
            plan.At = publishedAt;
            var previousPlan = await db.Set<PortfolioPlan>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.Active, ct);
            if (previousPlan is not null) previousPlan.Active = false;
            await db.SaveChangesAsync(ct);
            db.Add(plan);
            var rank = 0;
            foreach (var (pick, candidate, stop) in picks)
            {
                StageWatchPick(plan, pick, ++rank, stop, SetupKey(candidate), input.LastSession);
            }
            row.LastRunAt = now;
            Bump(row);
            Event(row, actor, "plan_published", $"{rank} selections for {input.Next.Date:yyyy-MM-dd}.", now);
            await EnqueueTelegramPlanAsync(row, plan, picks.Select(x => x.Candidate.Ticker).ToArray(), now, ct);
            return new PortfolioPlanResult(plan.Id, plan.TargetSession, picks.Select(x => x.Candidate.Ticker).ToArray(),
                true, row.Revision);
        }, ct, interactiveWatchlist: scheduledSession is null && finalistTickers is not null);

    private static decimal ValidatePickTerms(PortfolioPick pick, SwingPortfolioCandidate candidate)
    {
        if (pick.StopEvidenceId is not { Length: > 0 and <= 128 }
            || !candidate.ConfirmedSwingLows.TryGetValue(pick.StopEvidenceId, out var stop)
            || stop <= 0m || stop >= pick.Trigger || !Money(stop) || !Money(pick.Trigger) || !Money(pick.MaxEntry)
            || pick.Trigger > 1_000_000_000m || pick.MaxEntry > 1_000_000_000m || pick.MaxEntry < pick.Trigger
            || pick.Confidence is < 0m or > 100m || !Money(pick.Confidence) || pick.MaxQuantity <= 0)
            throw Invalid("A pick has invalid confidence, quantity or entry/stop evidence.");
        return stop;
    }

    private void StageWatchPick(PortfolioPlan plan, PortfolioPick pick, int rank, decimal stop, string setupKey, DateOnly last)
    {
        var item = new PortfolioWatchItem
        {
            Id = Guid.NewGuid(), PortfolioId = plan.PortfolioId, PlanId = plan.Id, Ticker = pick.Ticker!,
            Reason = pick.Reason!, FirstSession = plan.TargetSession, LastSession = last, SetupKey = setupKey,
            Rank = rank, Status = "active", Confidence = pick.Confidence, Trigger = pick.Trigger, MaxEntry = pick.MaxEntry,
            Stop = stop, MaxQuantity = pick.MaxQuantity
        };
        db.Add(item);
        db.Add(new PortfolioPlanSelection(item.PortfolioId, item.PlanId, item.Ticker, rank, item.Confidence, item.Reason,
            pick.StopEvidenceId!, stop, item.Trigger, item.MaxEntry, item.MaxQuantity));
        var thesis = pick.EntryThesis!;
        db.Add(new SwingEntryThesis(item.PortfolioId, item.PlanId, item.Ticker, item.Id, thesis.Setup, thesis.Confirmation,
            thesis.Invalidation, thesis.PriorityRationale, pick.Replacement?.PositionId, pick.Replacement?.Reason));
    }

    private static PortfolioPick ValidatePickThesis(PortfolioPick pick, int rank, List<PlanningHolding> holdings)
    {
        var reason = Text(pick.Reason, 2000, "Reason");
        var thesis = pick.EntryThesis ?? throw Invalid("Each pick needs an entryThesis.");
        var details = new PortfolioEntryThesis(
            Text(thesis.Setup, PortfolioEntryThesis.FieldLimit, "entryThesis.setup"),
            Text(thesis.Confirmation, PortfolioEntryThesis.FieldLimit, "entryThesis.confirmation"),
            Text(thesis.Invalidation, PortfolioEntryThesis.FieldLimit, "entryThesis.invalidation"),
            Text(thesis.PriorityRationale, PortfolioEntryThesis.FieldLimit, "entryThesis.priorityRationale"));
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { reason, details.Setup, details.Confirmation, details.Invalidation, details.PriorityRationale };
        if (distinct.Count != 5)
            throw Invalid("The selection reason and the four actionable thesis fields must be distinct.");
        var replacement = pick.Replacement;
        if (replacement is not null)
        {
            if (rank != 1 || !holdings.Any(h => h.Position.Id == replacement.PositionId && h.RotationReviewEligible))
                throw Invalid("Only rank 1 may nominate an open Swing position eligible for rotation review in this portfolio.");
            replacement = replacement with { Reason = Text(replacement.Reason, PortfolioReplacement.ReasonLimit, "replacement.reason") };
            if (!distinct.Add(replacement.Reason))
                throw Invalid("Provide a distinct comparative reason for replacing the nominated holding.");
        }
        return pick with { Reason = reason, EntryThesis = details, Replacement = replacement };
    }

    private async Task<PortfolioPlan?> AcceptedPlanAsync(PaperPortfolio row, PlanningInput input, CancellationToken ct)
    {
        var plan = await db.Set<PortfolioPlan>().AsNoTracking().SingleOrDefaultAsync(x => x.PortfolioId == row.Id
            && x.Active && x.TargetSession == input.Next.Date && x.ProfileVersion == input.Profile.Version, ct);
        if (plan is null || plan.AsOfSession != input.Previous.Date) return null;

        // Pin both provisional and final publications within their phase. A provisional
        // can be superseded once, after close, when the available evidence actually changes.
        var currentFormat = plan.SnapshotId.StartsWith("w3:", StringComparison.Ordinal);
        var provisional = currentFormat ? plan.SnapshotId.StartsWith("w3:p:", StringComparison.Ordinal)
            : plan.SnapshotId.StartsWith("w2:", StringComparison.Ordinal) ? plan.SnapshotId.StartsWith("w2:p:", StringComparison.Ordinal)
            : plan.At < input.Previous.Close;
        // The w2 hash included the old selection shortlist, so it is not comparable with w3.
        var unchanged = currentFormat ? plan.SnapshotId.StartsWith($"w3:p:{input.MaterialKey}:", StringComparison.Ordinal)
            : plan.SourceDigest == input.Evidence.SourceDigest;
        return provisional && !input.Evidence.IsIntraday && !unchanged ? null : plan;
    }

    private async Task<PortfolioPlanResult> ReplayAsync(PaperPortfolio row, PortfolioPlan plan, CancellationToken ct)
    {
        // Selections are immutable. Never reconstruct or reactivate mutable watch items on replay.
        var tickers = await db.Set<PortfolioPlanSelection>().AsNoTracking()
            .Where(x => x.PortfolioId == row.Id && x.PlanId == plan.Id && !db.Set<WatchlistPromotionItem>()
                .Any(a => a.PortfolioId == x.PortfolioId && a.PlanId == x.PlanId && a.Ticker == x.Ticker)).OrderBy(x => x.Rank)
            .Select(x => x.Ticker).ToArrayAsync(ct);
        return new(plan.Id, plan.TargetSession, tickers, false, row.Revision);
    }

    private async Task<(PortfolioExchangeSession Previous, PortfolioExchangeSession[] Upcoming)> PlanningSessionsAsync(
        PaperPortfolio row, DateTimeOffset now, CancellationToken ct, DateOnly? scheduledSession, PortfolioActor? caller = null)
    {
        if (row.Archived) throw Conflict("Portfolio is archived.");
        if (row.Strategy != "long_swing") throw Conflict("Watchlist planning is available only for Long Swing portfolios.");
        var previous = await Calendar(row).Where(x => x.Open <= now && x.VerifiedAt <= now)
            .OrderByDescending(x => x.Date).FirstOrDefaultAsync(ct) ?? throw Conflict("No exchange session is available.");
        var isIntraday = now < previous.Close;
        if (scheduledSession is { } intended)
        {
            var exchange = TimeZoneInfo.FindSystemTimeZoneById(row.Market == "india" ? "Asia/Kolkata" : "America/New_York");
            if (isIntraday || previous.Date != intended || intended != DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, exchange).DateTime))
                throw Conflict("Scheduled watchlist planning requires the intended verified session to have closed today in its exchange timezone.");
        }
        var current = isIntraday && scheduledSession is null && caller is { ScheduleJobId: null } chat
            && AzureSwingBinding.For(config, row)?.ChatPlanner == chat.PrincipalId;
        var start = previous.Open;
        var upcoming = await Calendar(row).Where(x => (current ? x.Open >= start : x.Open > now) && x.VerifiedAt <= now)
            .OrderBy(x => x.Date).Take(10).ToArrayAsync(ct);
        if (current && upcoming.Length > 0)
            previous = await Calendar(row).Where(x => x.Close <= start && x.VerifiedAt <= now)
                .OrderByDescending(x => x.Date).FirstOrDefaultAsync(ct) ?? throw Conflict("No verified prior completed session.");
        if (upcoming.Length != 10 || upcoming[0].Open > now.AddDays(10) || previous.Close < now.AddDays(-10))
            throw Conflict("Verified exchange calendar does not cover the planned watchlist lifetime.");
        return (previous, upcoming);
    }

    private async Task<PlanningInput> PlanningInputAsync(PaperPortfolio row, SwingPortfolioContextService source,
        DateTimeOffset now, CancellationToken ct, DateOnly? scheduledSession, bool budgeted = false, PortfolioActor? caller = null)
    {
        var (previous, upcoming) = await PlanningSessionsAsync(row, now, ct, scheduledSession, caller);
        var evidence = await source.BuildAsync(row.Market, previous.Date, now, ct, now < previous.Close);
        if (!evidence.Ready || string.IsNullOrEmpty(evidence.SourceDigest))
            throw Conflict($"Session data is not available ({string.Join(", ", evidence.Blockers)}).");
        var profile = await ReadProfileAsync(row, ct);
        var blocked = await BlockedPlanningTickersAsync(row, evidence, upcoming[0].Date, ct);
        var eligible = evidence with { Candidates = evidence.Candidates.Where(c => !blocked.Contains(c.Ticker)).ToArray() };
        var shortlist = budgeted ? BuildScreenUniverse(eligible) : BuildPlanningShortlist(eligible);
        var materialKey = Digest(JsonSerializer.Serialize(new
        {
            row.Id, row.Market, profile.Version, AsOf = previous.Date, Target = upcoming[0].Date,
            upcoming[0].Open, upcoming[0].Close, LastSession = upcoming[^1].Date,
            // Publishing a selection excludes it from further planning. This must not change
            // the material key used for concurrent publication replay; revision fences state.
            evidence.SourceDigest, Candidates = evidence.Candidates
        }, PlanningJson));
        var deadline = now >= upcoming[0].Open ? upcoming[0].Close : evidence.IsIntraday ? previous.Close : upcoming[0].Open;
        return new PlanningInput(previous, upcoming[0], profile, evidence, materialKey, upcoming[^1].Date, shortlist, deadline);
    }

    private static Dictionary<string, SwingPortfolioCandidate> CandidateSet(SwingPortfolioContextResult input) =>
        input.Candidates.Where(x => ValidTicker(x.Ticker) && (x.TechnicalQualified || x.FundamentalQualified))
            .OrderBy(x => x.Ticker, StringComparer.Ordinal).ToDictionary(x => x.Ticker, StringComparer.Ordinal);

    internal static PlanningShortlist BuildPlanningShortlist(SwingPortfolioContextResult input)
    {
        var available = CandidateSet(input);
        var ranked = available.Values.OrderByDescending(x => x.TechnicalQualified && x.FundamentalQualified)
            .ThenByDescending(x => x.Stage2.RsScore).ThenBy(x => x.Ticker, StringComparer.Ordinal)
            .Take(CandidateLimit);
        var candidates = new Dictionary<string, SwingPortfolioCandidate>(StringComparer.Ordinal);
        var rows = new List<object>();
        var tokens = 0;
        var bytes = 0;
        foreach (var candidate in ranked)
        {
            var row = PlanningCandidateRow(input, candidate);
            var line = JsonSerializer.Serialize(row, PlanningJson);
            // Reserve room for the Claw envelope, tool wrappers and per-row metadata.
            int rowTokens = PlanningTokenizer.Value.CountTokens(line) + 32;
            int rowBytes = Encoding.UTF8.GetByteCount(line) + 128;
            if (tokens + rowTokens > CandidateTokenBudget || bytes + rowBytes > CandidateByteBudget) continue;
            tokens += rowTokens;
            bytes += rowBytes;
            candidates.Add(candidate.Ticker, candidate);
            rows.Add(row);
        }
        if (available.Count > 0 && rows.Count == 0)
            throw Conflict("Candidate evidence exceeds the watchlist prompt budget.");
        return new PlanningShortlist(candidates, rows, available.Count);
    }

    private async Task<HashSet<string>> BlockedPlanningTickersAsync(PaperPortfolio row, SwingPortfolioContextResult evidence,
        DateOnly target, CancellationToken ct)
    {
        var blocked = (await Positions(row).AsNoTracking().Where(x => x.Status == "open").Select(x => x.Ticker)
            .ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = db.Set<PortfolioWatchItem>().AsNoTracking().Where(x => x.PortfolioId == row.Id);
        blocked.UnionWith(await items.Where(x => x.Status == "active" || x.Status == "removed" && x.LastSession >= target)
            .Select(x => x.Ticker).ToArrayAsync(ct));
        var setupKeys = evidence.Candidates.Select(SetupKey).Distinct().ToArray();
        if (setupKeys.Length != 0)
            blocked.UnionWith(await items.Where(x => setupKeys.Contains(x.SetupKey)).Select(x => x.Ticker).ToArrayAsync(ct));
        return blocked;
    }

    internal static string SetupKey(SwingPortfolioCandidate candidate)
    {
        var latestLow = candidate.SwingLowEvidence.OrderByDescending(x => x.PivotSession).ThenBy(x => x.Id).FirstOrDefault();
        var pivot = candidate.NearBreakout.OrderBy(x => x.DistancePct).ThenBy(x => x.Id).FirstOrDefault();
        return Digest(FormattableString.Invariant($"{candidate.Ticker}/{latestLow?.Id}/{pivot?.PivotPrice}"));
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
