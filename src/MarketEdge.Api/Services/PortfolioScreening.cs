using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Services;

public sealed record PlanningFinalistsRequest(string? SnapshotId, IReadOnlyList<string>? Tickers);
public sealed record PlanningFinalistSelectionRequest(string? SnapshotId, IReadOnlyList<string>? Tickers,
    PortfolioSelectionRequest? Selection);

public sealed partial class PortfolioService
{
    private const int FinalistLimit = 10;

    internal static PlanningShortlist BuildScreenUniverse(SwingPortfolioContextResult evidence)
    {
        var candidates = CandidateSet(evidence);
        // The first pass is an exhaustive compact screen, not a byte/token-limited pack of charts.
        return new(candidates, [], candidates.Count);
    }

    private static object PlanningCandidateRow(SwingPortfolioContextResult input, SwingPortfolioCandidate candidate) => new
    {
        candidate.Ticker, Stage2 = true, TechnicalHit = candidate.TechnicalQualified,
        FundamentalHit = candidate.FundamentalQualified,
        Technical = new { candidate.Stage2, candidate.ScannerMatches, candidate.SwingLowEvidence, candidate.MissingEvidence,
            input.SourceDigest, input.PriceBasis, input.IsIntraday },
        candidate.Fundamental, candidate.StockAi, ScannerPerformance = candidate.ScannerMatches.Select(match => new
            { match.ScannerName, match.SampleCount, match.Wins, match.WinRatePct, match.AverageReturnPct }).ToArray(),
        candidate.Breakout, candidate.NearBreakout,
        MovingAverages = new { candidate.Sma10, candidate.Sma20, candidate.Sma50, candidate.Sma200, candidate.Ema20,
            candidate.Ema10, candidate.Ema10AsOf, candidate.Ema10ReferenceClose, candidate.CloseVsEma10Pct },
        DailyCandles = candidate.Candles, candidate.ConfirmedSwingLows
    };

    private async Task<(PaperPortfolio Row, PlanningInput Input, DateTimeOffset Now)> ReadScreenInputAsync(
        PortfolioActor actor, Guid id, SwingPortfolioContextService source, DateOnly? scheduledSession, CancellationToken ct,
        bool interactiveWatchlist = false)
    {
        var row = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == actor.TenantId && x.Id == id, ct) ?? throw Missing();
        await AuthorizeAsync(row, actor, "plan", ct, interactiveWatchlist);
        var now = clock.GetUtcNow();
        return (row, await PlanningInputAsync(row, source, now, ct, scheduledSession, budgeted: true,
            caller: interactiveWatchlist ? actor : null), now);
    }

    public async Task<object> PlanningScreenAsync(PortfolioActor actor, Guid id, SwingPortfolioContextService source,
        CancellationToken ct, DateOnly? scheduledSession = null)
    {
        var (row, input, _) = await ReadScreenInputAsync(actor, id, source, scheduledSession, ct, interactiveWatchlist: scheduledSession is null);
        var snapshot = input.Snapshot(row.Revision, scheduledSession);
        if (await AcceptedPlanAsync(row, input, ct) is { } plan)
            return await PreparedScreenAsync(row, input, plan, snapshot, ct);
        return await EligibleScreenAsync(row, input, snapshot, null, ct);
    }

    private sealed record EligibleScreen(Guid PortfolioId, string Market, string SnapshotId, DateOnly TargetSession,
        object Session, object PortfolioBrief, object[] Candidates,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AcceptedPlanId)
    {
        public string SchemaVersion => "marketedge.swing-shadow.v1";
        public bool PrerequisitesReady => true;
        public int EligibleCount => Candidates.Length;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Preview => AcceptedPlanId.HasValue ? true : null;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TestMaxMicroUsd { get; init; }
    }

    private async Task<EligibleScreen> EligibleScreenAsync(PaperPortfolio row, PlanningInput input,
        string snapshot, Guid? previewOf, CancellationToken ct)
    {
        var candidates = input.Shortlist.Candidates.Values.OrderBy(x => x.Ticker, StringComparer.Ordinal)
            .Select(ScreenRow).ToArray();
        var brief = new
        {
            Preferences = CurrentPlanningPreferences(input.Profile.Instructions),
            row.Currency, Cash = await CashAsync(row, ct),
            OpenSwingPositions = await SwingPositions(row).CountAsync(p => p.Status == "open", ct),
            MaxOpenSwingPositions = SwingRotationPolicy.MaxOpenPositions
        };
        return new(row.Id, row.Market, snapshot, input.Next.Date, new { input.Next.Date, input.Next.Open, input.Next.Close },
            brief, candidates, previewOf);
    }

    internal static object ScreenRow(SwingPortfolioCandidate c)
    {
        var close = c.CompletedClose;
        // A near-pivot record belongs to a specific session; don't treat today's provisional scan (or
        // yesterday's stale pivot) as a completed observation. Prefer the closest documented pivot.
        var pivot = c.NearBreakout.Where(p => p.ScanDate == c.CompletedBarSession && p.PivotPrice > 0)
            .OrderBy(p => Math.Abs(p.PivotPrice - (close ?? 0m))).ThenBy(p => p.Id).FirstOrDefault();
        var stop = c.SwingLowEvidence.Where(l => l.ConfirmedSession <= c.CompletedBarSession && l.Price < close && l.Price > 0)
            .OrderByDescending(l => l.PivotSession).ThenBy(l => l.Id, StringComparer.Ordinal).FirstOrDefault();
        static decimal? Percent(decimal? delta, decimal? reference) => reference > 0 && delta.HasValue
            ? decimal.Round(100m * delta.Value / reference.Value, 4, MidpointRounding.AwayFromZero) : null;
        return new
        {
            c.Ticker, Rs = c.Stage2.RsScore, c.Stage2.RsRank, c.Stage2.Quadrant,
            c.Stage2.AdClassification, c.Stage2.AdRatio, Stage2Class = c.Stage2.Classification, c.Stage2.WeeksInStage2,
            TechnicalHit = c.TechnicalQualified, FundamentalHit = c.FundamentalQualified, c.CompletedBarSession,
            Ema10ExtensionPct = c.CloseVsEma10Pct, PivotDistancePct = Percent(pivot?.PivotPrice - close, close),
            StopDistancePct = Percent(close - stop?.Price, close), c.RangeContraction, RelVolume = c.VolumeRatio20
        };
    }

    private async Task<object> PreparedScreenAsync(PaperPortfolio row, PlanningInput input, PortfolioPlan plan,
        string snapshot, CancellationToken ct) => new
    {
        SchemaVersion = "marketedge.swing-shadow.v1", PortfolioId = row.Id, row.Market, SnapshotId = snapshot,
        TargetSession = input.Next.Date, Session = new { input.Next.Date, input.Next.Open, input.Next.Close },
        PrerequisitesReady = true, AcceptedPlan = await ReplayAsync(row, plan, ct)
    };

    internal static Dictionary<string, SwingPortfolioCandidate> ScopeFinalists(
        IReadOnlyDictionary<string, SwingPortfolioCandidate> eligible, IReadOnlyList<string> tickers)
    {
        ValidateFinalistTickers(tickers);
        var rows = new Dictionary<string, SwingPortfolioCandidate>(StringComparer.Ordinal);
        foreach (var ticker in tickers)
        {
            if (!eligible.TryGetValue(ticker, out var candidate))
                throw Invalid("A finalist is not eligible in this screen.");
            rows.Add(ticker, candidate);
        }
        return rows;
    }

    internal static HashSet<string> ValidateFinalistTickers(IReadOnlyList<string>? tickers)
    {
        if (tickers is null or { Count: > FinalistLimit }) throw Invalid("Expected 0–10 finalists.");
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ticker in tickers)
            if (!ValidTicker(ticker) || !set.Add(ticker)) throw Invalid("Invalid or duplicate finalist.");
        return set;
    }

    private async Task RequireScreenReservationAsync(PortfolioActor actor, PaperPortfolio row, PlanningInput input,
        string snapshot, CancellationToken ct)
    {
        if (ExplicitRun(actor,row))
        {
            if (input.Shortlist.AvailableCount != 0 && !await db.Set<PortfolioActivity>().AnyAsync(a =>
                a.Id == actor.WatchlistRunId && a.PortfolioId == row.Id && a.ActorId == actor.PrincipalId &&
                a.Kind == "watchlist_run_started" && a.Detail == snapshot, ct))
                throw Conflict("This watchlist run does not match the current screen.");
            return;
        }
        if (input.Shortlist.AvailableCount != 0 && !await db.Set<WatchlistBudgetReservation>().AsNoTracking()
            .AnyAsync(r => r.PortfolioId == row.Id && r.TargetSession == input.Next.Date
                && r.ActorId == actor.PrincipalId && r.SnapshotId == snapshot, ct))
            throw Conflict("A matching planning budget reservation is required for a nonempty screen.");
    }

    public async Task<object> PlanningFinalistsAsync(PortfolioActor actor, Guid id, PlanningFinalistsRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession = null)
    {
        var (row, input, now) = await ReadScreenInputAsync(actor, id, source, scheduledSession, ct, interactiveWatchlist: scheduledSession is null);
        ValidateFinalistTickers(request.Tickers);
        var snapshot = input.Snapshot(row.Revision, scheduledSession);
        var accepted = await AcceptedPlanAsync(row, input, ct);
        if (request.SnapshotId != snapshot && !(accepted is not null
            && accepted.SnapshotId == input.StorageKey(row.Revision - 1)
            && request.SnapshotId == input.Snapshot(row.Revision - 1, scheduledSession)))
            throw Conflict("Candidate snapshot or portfolio revision changed.");
        if (accepted is not null) return await PreparedScreenAsync(row, input, accepted, snapshot, ct);
        return await FinalistContextAsync(actor, row, input, now, snapshot, request.Tickers!, ct);
    }

    private async Task<object> FinalistContextAsync(PortfolioActor actor, PaperPortfolio row, PlanningInput input,
        DateTimeOffset now, string snapshot, IReadOnlyList<string> tickers, CancellationToken ct, PortfolioPlan? previewOf = null)
    {
        var id = row.Id;
        var candidates = ScopeFinalists(input.Shortlist.Candidates, tickers);
        if (previewOf is null) await RequireScreenReservationAsync(actor, row, input, snapshot, ct);
        else await RequirePreviewPermitAsync(actor, row, input, previewOf, snapshot, now, ct);
        var summary = await SummaryAsync(row, ct);
        var open = await PlanningHoldingsAsync(row, input.Previous, now, ct);
        var theses = await PositionThesesAsync(row, open.Select(h => h.Position), ct);
        var waiting = db.Set<PortfolioWatchItem>().Where(w => w.PortfolioId == id && w.Status == "active");
        var recent = await SwingPositions(row).AsNoTracking().Where(p => p.Status == "closed"
            && !waiting.Any(w => w.Ticker == p.Ticker))
            .OrderByDescending(p => p.ClosedAt).Take(20)
            .Select(p => new { p.Ticker, p.RealizedPnl, p.ClosedAt }).ToListAsync(ct);
        return new
        {
            SchemaVersion = "marketedge.swing-shadow.v1", SnapshotId = snapshot, PortfolioId = id, row.Market,
            AsOfSession = input.Previous.Date, Session = new { input.Next.Date, input.Next.Open, input.Next.Close },
            summary.Cash, PlanningEquity = summary.Equity,
            PlanningRegime = (await ResolveRegimeAsync(row, input.Next, now, ct)).Label, CostPerSharePerSide = 0m,
            PrerequisitesReady = true,
            SkillPrompt = $"Portfolio preferences: {CurrentPlanningPreferences(input.Profile.Instructions)}"
                + "\nReview only the supplied finalists; missing data is not evidence. A provisional candle is not a completed bar."
                + "\nMarketEdge recomputes 2% risk and uses a simulated 0.1% fee per side. maxQuantity is an upper bound only.",
            MaxSelected = FinalistLimit, MaxPromptBytes, MaxOpenSwingPositions = SwingRotationPolicy.MaxOpenPositions,
            Positions = open.Select(h => new
            {
                h.Position.Ticker, h.Position.Quantity, h.Position.Entry, h.Position.InitialStop, h.Position.CurrentStop,
                CompletedSma10 = input.Evidence.Sma10ByTicker.GetValueOrDefault(h.Position.Ticker),
                h.Position.Id, h.Position.OpenedAt, h.CompletedSessions, h.Position.LastPrice, h.Position.MarkAt,
                EntryThesis = theses.GetValueOrDefault(h.Position.Id)?.EntryThesis, h.RotationReviewEligible
            }),
            ClosedPositionContext = recent,
            Candidates = tickers.Select(t => PlanningCandidateRow(input.Evidence, candidates[t])).ToArray()
        };
    }

    public Task<PortfolioPlanResult> SubmitFinalistsAsync(PortfolioActor actor, Guid id,
        PlanningFinalistSelectionRequest request, SwingPortfolioContextService source, CancellationToken ct,
        DateOnly? scheduledSession = null)
    {
        var finalists = ValidateFinalistTickers(request.Tickers);
        var selection = request.Selection;
        if (string.IsNullOrEmpty(request.SnapshotId) || selection is null || request.SnapshotId != selection.SnapshotId
            || selection.Watchlist is null || selection.Watchlist.Count > finalists.Count
            || selection.Watchlist.Any(p => p?.Ticker is not { } ticker || !finalists.Contains(ticker)))
            throw Invalid("The selection must match the snapshot and contain only requested finalists.");
        return SubmitPlanAsync(actor, id, selection, source, ct, scheduledSession, request.Tickers!);
    }
}
