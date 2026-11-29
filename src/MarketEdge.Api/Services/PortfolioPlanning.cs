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
        PlanningShortlist Shortlist)
    {
        // Keep run identity independent of the optimistic write fence. Store both in the
        // existing column; callers only receive the opaque digest of their observed context.
        public string StorageKey(int revision) => FormattableString.Invariant(
            $"w2:{(Evidence.IsIntraday ? "p" : "f")}:{MaterialKey}:{revision}");
        public string Snapshot(int revision, DateOnly? scheduledSession) => Digest(StorageKey(revision)
            + (scheduledSession is { } day ? FormattableString.Invariant($":scheduled:{day:yyyy-MM-dd}") : ""));
    }

    private sealed record PlanningView(object Context, PortfolioPlanResult? Receipt);

    internal sealed record PlanningShortlist(
        IReadOnlyDictionary<string, SwingPortfolioCandidate> Candidates,
        IReadOnlyList<object> Rows, int AvailableCount);

    private static string CurrentPlanningPreferences(string instructions) => instructions == LegacyDefaultPreferences
        ? "Favor clear entries and confirmed swing-low stops; return no entries when no setup qualifies."
        : instructions;

    internal static async Task<string> ReadWatchlistInstructionsAsync(string market, CancellationToken ct)
    {
        var skill = market switch
        {
            "india" => "india-swing-watchlist",
            "us" => "us-swing-watchlist",
            _ => throw Conflict("Unsupported watchlist market.")
        };
        var root = Path.Combine(AppContext.BaseDirectory, "Ai");
        var marketSkill = await File.ReadAllTextAsync(Path.Combine(root, skill, "SKILL.md"), ct);
        var selectionRules = await File.ReadAllTextAsync(Path.Combine(root, "long-swing-selection.md"), ct);
        if (string.IsNullOrWhiteSpace(marketSkill) || string.IsNullOrWhiteSpace(selectionRules))
            throw new InvalidDataException("A required watchlist skill is empty.");
        return $"{marketSkill.TrimEnd()}\n\n{selectionRules.TrimEnd()}";
    }

    public async Task<object> PlanningContextAsync(PortfolioActor actor, Guid id, SwingPortfolioContextService source,
        CancellationToken ct, DateOnly? scheduledSession = null)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "plan", ct);
        return (await BuildPlanningContextAsync(row, source, ct, scheduledSession)).Context;
    }

    private async Task<PlanningView> BuildPlanningContextAsync(PaperPortfolio row, SwingPortfolioContextService source,
        CancellationToken ct, DateOnly? scheduledSession = null)
    {
        var id = row.Id;
        var input = await PlanningInputAsync(row, source, clock.GetUtcNow(), ct, scheduledSession);
        var snapshotId = input.Snapshot(row.Revision, scheduledSession);
        var session = new { input.Next.Date, input.Next.Open, input.Next.Close };
        if (await AcceptedPlanAsync(row, input, ct) is { } accepted)
        {
            var receipt = await ReplayAsync(row, accepted, ct);
            return new(new
            {
                SchemaVersion = "marketedge.swing-shadow.v1", SnapshotId = snapshotId, PortfolioId = id,
                row.Market, Session = session, PrerequisitesReady = true, AcceptedPlan = receipt
            }, receipt);
        }
        var summary = await SummaryAsync(row, ct);
        var open = await SwingPositions(row).AsNoTracking().Where(x => x.Status == "open").OrderBy(x => x.Ticker).ToListAsync(ct);
        var recent = await SwingPositions(row).AsNoTracking().Where(x => x.Status == "closed")
            .OrderByDescending(x => x.ClosedAt).Take(20)
            .Select(x => new { x.Ticker, x.RealizedPnl, x.ClosedAt }).ToListAsync(ct);
        var eligible = input.Shortlist.Candidates;
        var dataNote = input.Evidence.IsIntraday
            ? "The current session is open; its candle is provisional."
            : "Use the available session data and do not assume complete coverage.";
        var history = await WatchHistoryAsync(row, eligible.Keys.ToArray(), input.Next.Date, ct);
        var watchlist = eligible.Values.Select(candidate => (candidate.Ticker, Item: Existing(candidate, history)))
            .Where(item => item.Item is not null).ToDictionary(item => item.Ticker, item => new
            {
                item.Item!.Id,
                LastAllowedSession = item.Item.Status == "removed" && history.PlansForTarget.Contains(item.Item.PlanId)
                    ? input.Previous.Date : item.Item.LastSession
            }, StringComparer.Ordinal);
        return new(new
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
            Positions = open.Select(position => new
            {
                position.Ticker, position.Quantity, position.Entry, position.InitialStop, position.CurrentStop,
                CompletedSma10 = input.Evidence.Sma10ByTicker.GetValueOrDefault(position.Ticker)
            }),
            CurrentWatchlist = watchlist,
            ClosedPositionContext = recent,
            Candidates = input.Shortlist.Rows
        }, null);
    }

    public async Task<PortfolioPlanResult> RunWatchlistAsync(PortfolioActor owner, Guid id, SwingPortfolioContextService source,
        IAzureAiFoundryClient foundry, ILogger<PortfolioService> logger, CancellationToken ct)
    {
        var row = await Owned(owner).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        var view = await BuildPlanningContextAsync(row, source, ct);
        if (view.Receipt is { } accepted) return accepted;
        var payload = JsonSerializer.Serialize(view.Context, PlanningJson);
        if (Encoding.UTF8.GetByteCount(payload) > MaxPromptBytes) throw Conflict("Planning context exceeds the model prompt budget.");

        var instructions = await ReadWatchlistInstructionsAsync(row.Market, ct);
        PortfolioSelectionRequest request;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        try
        {
            var response = await foundry.CreateResponseAsync(instructions,
                payload, enableWebSearch: false, maxOutputTokens: 8192, cancellationToken: deadline.Token);
            request = JsonSerializer.Deserialize<PortfolioSelectionRequest>(response.OutputText, PlanningJson)
                ?? throw new JsonException("Missing planning reply.");
            if (request.Watchlist is null || request.PortfolioId == Guid.Empty || string.IsNullOrEmpty(request.SnapshotId)
                || request.TargetSession == default)
                throw new JsonException("Incomplete planning reply.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Watchlist model timed out for portfolio {PortfolioId}.", id);
            throw new PortfolioError(504, "The watchlist model timed out. The existing watchlist was not changed.");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            logger.LogWarning("Watchlist model failed for portfolio {PortfolioId}: {ErrorType}.", id, exception.GetType().Name);
            throw new PortfolioError(502, "The watchlist model did not return a usable plan. The existing watchlist was not changed.");
        }
        return await PublishPlanAsync(owner, id, request, source, null, ct);
    }

    public Task<PortfolioPlanResult> SubmitPlanAsync(PortfolioActor actor, Guid id, PortfolioSelectionRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession = null) =>
        PublishPlanAsync(actor, id, request, source, "plan", ct, scheduledSession);

    private Task<PortfolioPlanResult> PublishPlanAsync(PortfolioActor actor, Guid id, PortfolioSelectionRequest request,
        SwingPortfolioContextService source, string? capability, CancellationToken ct, DateOnly? scheduledSession = null) =>
        MutateAsync<PortfolioPlanResult>(actor, id, capability, async (row, now) =>
        {
            if (request.PortfolioId != id || request.Watchlist is null or { Count: > MaxWatchlist })
                throw Invalid("Invalid portfolio or watchlist size.");
            var input = await PlanningInputAsync(row, source, now, ct, scheduledSession);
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

            var plan = new PortfolioPlan
            {
                Id = Guid.NewGuid(), PortfolioId = id, TargetSession = input.Next.Date, AsOfSession = input.Previous.Date,
                SnapshotId = input.StorageKey(row.Revision), SourceDigest = input.Evidence.SourceDigest!, ProfileVersion = input.Profile.Version,
                At = now, Active = true
            };
            var eligible = input.Shortlist.Candidates;
            var tickers = new HashSet<string>(StringComparer.Ordinal);
            var held = (await SwingPositions(row).Where(x => x.Status == "open").Select(x => x.Ticker).ToArrayAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var active = await db.Set<PortfolioWatchItem>().Where(x => x.PortfolioId == id && x.Status == "active").ToListAsync(ct);
            var history = await WatchHistoryAsync(row, eligible.Keys.ToArray(), input.Next.Date, ct);
            var picks = new List<(PortfolioPick Pick, SwingPortfolioCandidate Candidate, decimal Stop, PortfolioWatchItem? Existing, string Reason)>();
            foreach (var pick in request.Watchlist)
            {
                if (pick is null || !ValidTicker(pick.Ticker) || !tickers.Add(pick.Ticker!) || held.Contains(pick.Ticker!)
                    || !eligible.TryGetValue(pick.Ticker!, out var candidate)
                    || pick.StopEvidenceId is not { Length: > 0 and <= 128 }
                    || !candidate.ConfirmedSwingLows.TryGetValue(pick.StopEvidenceId, out var stop)
                    || stop <= 0m || stop >= pick.Trigger || !Money(stop) || !Money(pick.Trigger) || !Money(pick.MaxEntry)
                    || pick.Trigger > 1_000_000_000m || pick.MaxEntry > 1_000_000_000m || pick.MaxEntry < pick.Trigger
                    || pick.Confidence is < 0m or > 100m || !Money(pick.Confidence) || pick.MaxQuantity <= 0)
                    throw Invalid("A pick is duplicate, ineligible, or has invalid confidence, quantity or entry/stop evidence.");
                var previous = Existing(candidate, history);
                if (previous is not null && (previous.LastSession < input.Next.Date || previous.Status == "expired"
                    || previous.Status == "removed" && history.PlansForTarget.Contains(previous.PlanId)))
                    throw Conflict($"{pick.Ticker} setup has expired or was removed from this session.");
                picks.Add((pick, candidate, stop, previous, Text(pick.Reason, 2000, "Reason")));
            }

            var previousPlan = await db.Set<PortfolioPlan>().SingleOrDefaultAsync(x => x.PortfolioId == id && x.Active, ct);
            if (previousPlan is not null) previousPlan.Active = false;
            var retained = picks.Select(x => x.Existing?.Id).ToHashSet();
            foreach (var item in active.Where(x => !retained.Contains(x.Id)))
                item.Status = item.LastSession < input.Next.Date ? "expired" : "omitted";
            await db.SaveChangesAsync(ct);
            db.Add(plan);
            var rank = 0;
            foreach (var (pick, candidate, stop, existing, reason) in picks)
            {
                var item = existing ?? new PortfolioWatchItem
                {
                    Id = Guid.NewGuid(), PortfolioId = id, Ticker = candidate.Ticker, Reason = reason,
                    FirstSession = input.Next.Date, LastSession = input.LastSession, SetupKey = SetupKey(candidate)
                };
                item.PlanId = plan.Id;
                item.Rank = ++rank;
                item.Status = "active";
                item.Reason = reason;
                item.Confidence = pick.Confidence;
                item.Trigger = pick.Trigger;
                item.MaxEntry = pick.MaxEntry;
                item.Stop = stop;
                item.MaxQuantity = pick.MaxQuantity;
                if (existing is null) db.Add(item);
                db.Add(new PortfolioPlanSelection(id, plan.Id, candidate.Ticker, rank, pick.Confidence, reason,
                    pick.StopEvidenceId!, stop, pick.Trigger, pick.MaxEntry, pick.MaxQuantity));
            }
            row.LastRunAt = now;
            Bump(row);
            Event(row, actor, "plan_published", $"{rank} selections for {input.Next.Date:yyyy-MM-dd}.", now);
            return new PortfolioPlanResult(plan.Id, plan.TargetSession, picks.Select(x => x.Candidate.Ticker).ToArray(),
                true, row.Revision);
        }, ct);

    private async Task<PortfolioPlan?> AcceptedPlanAsync(PaperPortfolio row, PlanningInput input, CancellationToken ct)
    {
        var plan = await db.Set<PortfolioPlan>().AsNoTracking().SingleOrDefaultAsync(x => x.PortfolioId == row.Id
            && x.Active && x.TargetSession == input.Next.Date && x.ProfileVersion == input.Profile.Version, ct);
        if (plan is null || plan.AsOfSession != input.Previous.Date) return null;

        // Pin both provisional and final publications within their phase. A provisional
        // can be superseded once, after close, when the available evidence actually changes.
        var versioned = plan.SnapshotId.StartsWith("w2:", StringComparison.Ordinal);
        var provisional = versioned ? plan.SnapshotId.StartsWith("w2:p:", StringComparison.Ordinal)
            : plan.At < input.Previous.Close;
        var unchanged = versioned ? plan.SnapshotId.StartsWith($"w2:p:{input.MaterialKey}:", StringComparison.Ordinal)
            : plan.SourceDigest == input.Evidence.SourceDigest;
        return provisional && !input.Evidence.IsIntraday && !unchanged ? null : plan;
    }

    private async Task<PortfolioPlanResult> ReplayAsync(PaperPortfolio row, PortfolioPlan plan, CancellationToken ct)
    {
        // Selections are immutable. Never reconstruct or reactivate mutable watch items on replay.
        var tickers = await db.Set<PortfolioPlanSelection>().AsNoTracking()
            .Where(x => x.PortfolioId == row.Id && x.PlanId == plan.Id).OrderBy(x => x.Rank)
            .Select(x => x.Ticker).ToArrayAsync(ct);
        return new(plan.Id, plan.TargetSession, tickers, false, row.Revision);
    }

    private async Task<PlanningInput> PlanningInputAsync(PaperPortfolio row, SwingPortfolioContextService source,
        DateTimeOffset now, CancellationToken ct, DateOnly? scheduledSession)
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
        var upcoming = await Calendar(row).Where(x => x.Open > now && x.VerifiedAt <= now)
            .OrderBy(x => x.Date).Take(10).ToArrayAsync(ct);
        if (upcoming.Length != 10 || upcoming[0].Open > now.AddDays(10) || previous.Close < now.AddDays(-10))
            throw Conflict("Verified exchange calendar does not cover the planned watchlist lifetime.");
        var evidence = await source.BuildAsync(row.Market, previous.Date, now, ct, isIntraday);
        if (!evidence.Ready || string.IsNullOrEmpty(evidence.SourceDigest))
            throw Conflict($"Session data is not available ({string.Join(", ", evidence.Blockers)}).");
        var profile = await ReadProfileAsync(row, ct);
        var shortlist = BuildPlanningShortlist(evidence);
        var materialKey = Digest(JsonSerializer.Serialize(new
        {
            row.Id, row.Market, profile.Version, AsOf = previous.Date, Target = upcoming[0].Date,
            upcoming[0].Open, upcoming[0].Close, LastSession = upcoming[^1].Date,
            evidence.SourceDigest, Shortlist = shortlist.Candidates.Values
        }, PlanningJson));
        return new PlanningInput(previous, upcoming[0], profile, evidence, materialKey, upcoming[^1].Date, shortlist);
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
            var row = new
            {
                candidate.Ticker, Stage2 = true, TechnicalHit = candidate.TechnicalQualified,
                FundamentalHit = candidate.FundamentalQualified,
                Technical = new { candidate.Stage2, candidate.ScannerMatches, candidate.SwingLowEvidence, candidate.MissingEvidence,
                    input.SourceDigest, input.PriceBasis, input.IsIntraday },
                candidate.Fundamental, candidate.StockAi, ScannerPerformance = candidate.ScannerMatches.Select(match => new
                    { match.ScannerName, match.SampleCount, match.Wins, match.WinRatePct, match.AverageReturnPct }).ToArray(),
                candidate.Breakout, candidate.NearBreakout,
                MovingAverages = new { candidate.Sma10, candidate.Sma20, candidate.Sma50, candidate.Sma200, candidate.Ema20 },
                DailyCandles = candidate.Candles, candidate.ConfirmedSwingLows
            };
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

    private sealed record WatchHistory(IReadOnlyList<PortfolioWatchItem> Items, HashSet<Guid> PlansForTarget);

    private async Task<WatchHistory> WatchHistoryAsync(PaperPortfolio row, string[] tickers, DateOnly target, CancellationToken ct)
    {
        var plans = await db.Set<PortfolioPlan>().AsNoTracking()
            .Where(x => x.PortfolioId == row.Id && x.TargetSession == target)
            .Select(x => x.Id).ToArrayAsync(ct);
        var items = await db.Set<PortfolioWatchItem>().Where(x => x.PortfolioId == row.Id && tickers.Contains(x.Ticker))
            .OrderByDescending(x => x.FirstSession).ToListAsync(ct);
        return new WatchHistory(items, plans.ToHashSet());
    }

    private static PortfolioWatchItem? Existing(SwingPortfolioCandidate candidate, WatchHistory history)
    {
        if (history.Items.FirstOrDefault(x => x.Ticker == candidate.Ticker && x.Status == "removed"
            && history.PlansForTarget.Contains(x.PlanId)) is { } removed)
            return removed;
        if (history.Items.FirstOrDefault(x => x.Ticker == candidate.Ticker && x.Status == "active") is { } active)
            return active;
        var key = SetupKey(candidate);
        return history.Items.FirstOrDefault(x => x.Ticker == candidate.Ticker && x.SetupKey == key && x.Status != "converted");
    }

    private static string SetupKey(SwingPortfolioCandidate candidate)
    {
        var latestLow = candidate.SwingLowEvidence.OrderByDescending(x => x.PivotSession).ThenBy(x => x.Id).FirstOrDefault();
        var pivot = candidate.NearBreakout.OrderBy(x => x.DistancePct).ThenBy(x => x.Id).FirstOrDefault();
        return Digest(FormattableString.Invariant($"{candidate.Ticker}/{latestLow?.Id}/{pivot?.PivotPrice}"));
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
