using System.Data;
using System.Globalization;
using System.Text.Json;
using MarketEdge.Api.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MarketEdge.Api.Services;

public sealed record SwingPortfolioContextResult(
    string Market, DateOnly AsOfSession, bool Ready, IReadOnlyList<SwingPortfolioCandidate> Candidates,
    IReadOnlyList<string> Blockers)
{
    public string SchemaVersion => "swing-context/v1";
    public IReadOnlyList<string> CandleColumns { get; } = ["date", "open", "high", "low", "close", "volume"];
    public string PriceBasis => "stored_ohlcv_unadjusted_for_dividends_no_adjclose";
    public string ExchangeTimeZone => Market == "india" ? "Asia/Kolkata" : "America/New_York";
    public string IndicatorMethod => "SMA: close arithmetic mean; EMA10/20: same-period SMA seed, 2/(period+1) smoothing, latest up to 200 completed daily bars; no gaps across invalid rows";
    public string SwingLowMethod => "swing-low/v1: strict two-bar pivot on both sides, confirmed on second following completed bar, pivot within latest 60 bars";
    public bool IsIntraday { get; init; }
    public DateTime? CutoffUtc { get; init; }
    public string? SourceDigest { get; init; }
    public SwingPortfolioCoverage? Coverage { get; init; }
    // Not sent alongside candidate candles. Used by execution-side services where available.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, decimal?> Sma10ByTicker { get; init; } =
        new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
}

public sealed record SwingPortfolioCoverage(
    int UniverseCount, string UniverseDigest, string BarUniverseDigest, int FundamentalHitCount,
    string FundamentalHitDigest, IReadOnlyList<SwingPortfolioScannerCoverage> Scanners,
    int Stage2RunId, string Stage2Week);
public sealed record SwingPortfolioScannerCoverage(string Name, int HitCount, string HitDigest);

public sealed record SwingPortfolioCandidate(
    string Ticker, string CompanyName, string SectorName, SwingPortfolioStage2 Stage2,
    decimal? Sma10, decimal? Sma20, decimal? Sma50, decimal? Sma200, decimal? Ema20,
    IReadOnlyList<object?[]> Candles, IReadOnlyDictionary<string, decimal> ConfirmedSwingLows,
    IReadOnlyList<SwingPortfolioSwingLow> SwingLowEvidence,
    IReadOnlyList<SwingPortfolioScannerMatch> ScannerMatches,
    SwingPortfolioFundamental? Fundamental, IReadOnlyList<SwingPortfolioBreakout> Breakout,
    IReadOnlyList<SwingPortfolioNearBreakout> NearBreakout, SwingPortfolioStockAi? StockAi,
    IReadOnlyList<string> MissingEvidence)
{
    public bool TechnicalQualified => ScannerMatches.Count > 0;
    public bool FundamentalQualified => Fundamental?.Side == "long";
    public decimal? OpenGapPct { get; init; }
    public decimal? VolumeRatio20 { get; init; }
    public decimal? Ema10 { get; init; }
    public DateOnly? Ema10AsOf { get; init; }
    public decimal? Ema10ReferenceClose { get; init; }
    public decimal? CloseVsEma10Pct { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public DateOnly? CompletedBarSession { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public decimal? CompletedClose { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public decimal? RangeContraction { get; init; }
}

public sealed record SwingPortfolioStage2(int RunId, string WeekNumber, string? Classification,
    int? WeeksInStage2, decimal? RsScore, int? RsRank, decimal? MomentumScore,
    string? Quadrant = null, string? AdClassification = null, decimal? AdRatio = null);
public sealed record SwingPortfolioSwingLow(string Id, DateOnly PivotSession, DateOnly ConfirmedSession, decimal Price);
public sealed record SwingPortfolioScannerMatch(int Id, int RunId, DateOnly ScanDate, string ScannerName,
    decimal? ClosePrice, decimal? DayChangePct, long? Volume, decimal? RelVolume, int? RsRating,
    string? TriggerDetails, int? SampleCount, int? Wins, decimal? AverageReturnPct)
{
    public decimal? WinRatePct => SampleCount > 0 ? 100m * Wins / SampleCount : null;
}
public sealed record SwingPortfolioFundamental(int RunId, DateOnly EarningsDate, DateTime UpdatedAt, string? Side,
    decimal? EpsBeatPct, decimal? OpmExpansionYoyPct, decimal? OperatingProfitExpansionYoyPct,
    DateOnly? LatestRatingDate, string? LatestRatingGrade, string? LatestRatingAction, decimal? TargetMeanPrice,
    decimal? FundamentalConfidence, decimal? TechnicalConfidence, decimal? OverallConfidence);
public sealed record SwingPortfolioBreakout(int Id, string TradeType, string? EntryScanner, DateTime EntryAt,
    decimal EntryPrice, DateTime? ExitAt, decimal? PnlPct, decimal? ConfidenceScore);
public sealed record SwingPortfolioNearBreakout(int Id, string TradeType, DateOnly ScanDate, decimal LastClose,
    decimal PivotPrice, decimal DistancePct, decimal? RelVolume, bool VolumeConfirmed, int ScannerHitCount);
public sealed record SwingPortfolioStockAi(long Id, string WeekNumber, string SchemaVersion, string SkillVersion,
    string Model, DateTime UpdatedAt, string? Assessment, decimal? IntrinsicValueLow, decimal? IntrinsicValueHigh);

public sealed class SwingPortfolioContextService(MarketEdgeDbContext db)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SwingPortfolioContextResult> BuildAsync(string market, DateOnly asOfSession,
        DateTimeOffset observedAt, CancellationToken ct, bool isIntraday = false, IReadOnlyList<string>? additionalTickers = null)
    {
        if (market is not ("india" or "us")) throw new ArgumentOutOfRangeException(nameof(market));
        if (!db.Database.IsSqlServer()) return Blocked(market, asOfSession, "session_context_requires_sql_server");
        var utc = observedAt.UtcDateTime;
        var cutoff = utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = "dbo.SwingPortfolioContextAvailable";
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
            command.Parameters.Add(new SqlParameter("@Market", SqlDbType.NVarChar, 10) { Value = market });
            command.Parameters.Add(new SqlParameter("@SessionDate", SqlDbType.Date) { Value = asOfSession });
            command.Parameters.Add(new SqlParameter("@CutoffUtc", SqlDbType.DateTime2) { Scale = 0, Value = cutoff });
            if (additionalTickers is { Count: > 0 })
                command.Parameters.Add(new SqlParameter("@AdditionalBarTickers", SqlDbType.NVarChar, -1)
                    { Value = JsonSerializer.Serialize(additionalTickers, JsonOptions) });

            // Production snapshots contain several MB of JSON. Read the LOB sequentially
            // rather than buffering the entire row inside SqlClient's ReadAsync.
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow | CommandBehavior.SequentialAccess, ct);
            if (!await reader.ReadAsync(ct)) return Blocked(market, asOfSession, "no_session_context_response");
            if (!reader.GetBoolean(0))
                return Blocked(market, asOfSession, reader.IsDBNull(1) ? "not_ready" : reader.GetString(1));
            if (reader.IsDBNull(2)) return Blocked(market, asOfSession, "session_context_missing");
            var digest = reader.GetString(2);
            if (reader.IsDBNull(3)) return Blocked(market, asOfSession, "session_context_missing");
            var coverage = JsonSerializer.Deserialize<SwingPortfolioCoverage>(reader.GetString(3), JsonOptions);
            if (reader.IsDBNull(4)) return Blocked(market, asOfSession, "session_context_missing");
            using var payload = reader.GetTextReader(4);
            var input = JsonSerializer.Deserialize<RawPayload>(await payload.ReadToEndAsync(ct), JsonOptions);
            if (coverage is null || input is null) return Blocked(market, asOfSession, "session_context_missing");
            var candidates = input.Candidates?.Select(row => Project(row, asOfSession, isIntraday))
                .OrderBy(row => row.Ticker, StringComparer.Ordinal).ToArray() ?? [];
            var sma10 = candidates.ToDictionary(row => row.Ticker, row => row.Sma10, StringComparer.OrdinalIgnoreCase);
            foreach (var group in (input.AdditionalCloses ?? []).GroupBy(row => row.Ticker, StringComparer.OrdinalIgnoreCase))
            {
                var recent = group.Where(row => !isIntraday || row.BarDate < asOfSession)
                    .OrderBy(row => row.BarDate).TakeLast(10).ToArray();
                sma10.Add(group.Key, recent.Length == 10 && recent.All(row => row.Close > 0)
                    ? Round(recent.Average(row => row.Close!.Value)) : null);
            }

            return new(market, asOfSession, true, candidates, [])
            {
                IsIntraday = isIntraday,
                CutoffUtc = cutoff,
                SourceDigest = digest,
                Coverage = coverage,
                Sma10ByTicker = sma10
            };
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            // The dacpac can be deployed separately from the API.
            return Blocked(market, asOfSession, "session_context_schema_unavailable");
        }
        catch (JsonException)
        {
            return Blocked(market, asOfSession, "invalid_session_context_payload");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static SwingPortfolioContextResult Blocked(string market, DateOnly session, string blocker)
        => new(market, session, false, [], [blocker]);

    private static decimal Round(decimal value) => decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    internal static SwingPortfolioCandidate Project(RawCandidate candidate, DateOnly? session = null, bool isIntraday = false)
    {
        var stored = candidate.Bars ?? [];
        var chart = stored.Where(IsValidBar).TakeLast(60).ToArray();
        // A provisional session candle is visible in the chart, but cannot confirm a pivot or update a daily average.
        var bars = isIntraday && session.HasValue ? stored.Where(bar => bar.BarDate < session.Value).ToArray() : stored;
        var usable = bars.Reverse().TakeWhile(IsValidBar).Reverse().ToArray();
        decimal? Sma(int period) => usable.Length >= period
            ? Round(usable.TakeLast(period).Average(row => row.Close!.Value)) : null;
        var sma10 = Sma(10);
        var sma20 = Sma(20);
        var sma50 = Sma(50);
        var sma200 = Sma(200);
        decimal? Ema(int period)
        {
            if (usable.Length < period) return null;
            var ema = usable.Take(period).Average(row => row.Close!.Value);
            foreach (var row in usable.Skip(period)) ema += (row.Close!.Value - ema) * 2m / (period + 1);
            return ema;
        }
        var ema10 = Ema(10);
        var ema20 = Ema(20);

        var lows = new List<SwingPortfolioSwingLow>();
        for (var i = Math.Max(2, bars.Length - 60); i + 2 < bars.Length; i++)
        {
            var bar = bars[i];
            if (!IsValidBar(bar) || !IsValidBar(bars[i - 1]) || !IsValidBar(bars[i - 2])
                || !IsValidBar(bars[i + 1]) || !IsValidBar(bars[i + 2])) continue;
            if (bar.Low >= bars[i - 1].Low || bar.Low >= bars[i - 2].Low
                || bar.Low >= bars[i + 1].Low || bar.Low >= bars[i + 2].Low) continue;

            var confirmed = bars[i + 2].BarDate;
            var id = FormattableString.Invariant($"swing-low/v1:{bar.BarDate:yyyy-MM-dd}:{confirmed:yyyy-MM-dd}");
            lows.Add(new(id, bar.BarDate, confirmed, bar.Low!.Value));
        }
        lows.Reverse();

        var matches = candidate.ScannerMatches ?? [];
        var breakout = candidate.Breakout ?? [];
        var near = candidate.NearBreakout ?? [];
        var missing = new List<string>();
        if (chart.Length < 60) missing.Add("incomplete_60_bar_history");
        if (stored.TakeLast(60).Any(bar => !IsValidBar(bar))) missing.Add("invalid_historical_ohlcv");
        if (session.HasValue && !chart.Any(bar => bar.BarDate == session.Value)) missing.Add("session_bar_missing_or_invalid");
        else if (isIntraday) missing.Add("session_bar_provisional");
        if (sma10 is null) missing.Add("insufficient_sma10_history");
        if (sma20 is null) missing.Add("insufficient_sma20_history");
        if (sma50 is null) missing.Add("insufficient_sma50_history");
        if (sma200 is null) missing.Add("insufficient_sma200_history");
        if (ema10 is null) missing.Add("insufficient_ema10_history");
        if (ema20 is null) missing.Add("insufficient_ema20_history");
        if (candidate.Fundamental is null) missing.Add("no_dated_fundamental_idea");
        if (matches.Any(row => row.SampleCount is null)) missing.Add("scanner_performance_no_closed_samples");
        if (breakout.Length == 0) missing.Add("no_recent_breakout");
        if (near.Length == 0) missing.Add("no_session_near_breakout");
        if (candidate.StockAi?.Assessment is null) missing.Add("no_stored_stock_ai_valuation");
        if (lows.Count == 0) missing.Add("no_confirmed_swing_low");

        var historicalVolume = usable.Length >= 21 ? usable.Skip(usable.Length - 21).Take(20)
            .Average(row => (decimal)row.Volume!.Value) : 0m;
        // Compare mean normalized daily ranges over disjoint windows; do not bridge an invalid bar.
        static decimal Range(RawBar bar) => (bar.High!.Value - bar.Low!.Value) / bar.Close!.Value;
        var priorRange = usable.Length >= 15 ? usable[^15..^5].Average(Range) : 0m;
        return new(candidate.Ticker, candidate.CompanyName, candidate.SectorName, candidate.Stage2,
            sma10, sma20, sma50, sma200, ema20 is { } slow ? Round(slow) : null,
            chart.Select(bar => new object?[] { bar.BarDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                bar.Open, bar.High, bar.Low, bar.Close, bar.Volume }).ToArray(),
            lows.ToDictionary(low => low.Id, low => low.Price, StringComparer.Ordinal),
            lows, matches, candidate.Fundamental, breakout, near, candidate.StockAi, missing)
        {
            CompletedBarSession = usable.LastOrDefault()?.BarDate,
            CompletedClose = usable.LastOrDefault()?.Close,
            RangeContraction = priorRange > 0m ? Round(usable[^5..].Average(Range) / priorRange) : null,
            Ema10 = ema10 is { } fast ? Round(fast) : null,
            Ema10AsOf = ema10.HasValue ? usable[^1].BarDate : null,
            Ema10ReferenceClose = ema10.HasValue ? usable[^1].Close : null,
            CloseVsEma10Pct = ema10 is > 0m ? Round(100m * (usable[^1].Close!.Value / ema10.Value - 1m)) : null,
            OpenGapPct = usable.Length >= 2 ? Round(100m * (usable[^1].Open!.Value / usable[^2].Close!.Value - 1m)) : null,
            VolumeRatio20 = historicalVolume > 0 ? Round(usable[^1].Volume!.Value / historicalVolume) : null
        };
    }

    private static bool IsValidBar(RawBar bar) =>
        bar.Open > 0 && bar.Close > 0 && bar.Low > 0 && bar.Volume >= 0
        && bar.High >= bar.Open && bar.High >= bar.Close && bar.Low <= bar.Open && bar.Low <= bar.Close;

    internal sealed record RawBar(DateOnly BarDate, decimal? Open, decimal? High, decimal? Low, decimal? Close, long? Volume);
    internal sealed record RawCandidate(string Ticker, string CompanyName, string SectorName, SwingPortfolioStage2 Stage2,
        RawBar[]? Bars, SwingPortfolioScannerMatch[]? ScannerMatches, SwingPortfolioFundamental? Fundamental,
        SwingPortfolioBreakout[]? Breakout, SwingPortfolioNearBreakout[]? NearBreakout, SwingPortfolioStockAi? StockAi);
    private sealed record RawClose(string Ticker, DateOnly BarDate, decimal? Close);
    private sealed record RawPayload(RawClose[]? AdditionalCloses, RawCandidate[]? Candidates);
}
