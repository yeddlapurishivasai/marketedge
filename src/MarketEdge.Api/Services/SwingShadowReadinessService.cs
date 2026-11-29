using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed class SwingShadowReadinessService(MarketEdgeDbContext db)
{
    public async Task<SwingShadowReadinessDto> InspectAsync(string market, DateOnly session, CancellationToken ct)
    {
        var (bars, scanHits, regime) = market switch
        {
            "india" => await InspectMarketAsync(
                market, session, db.IndianBars1D, db.IndianTechnicalScannerResults, db.IndianRegimeSnapshots, ct),
            "us" => await InspectMarketAsync(
                market, session, db.USBars1D, db.USTechnicalScannerResults, db.USRegimeSnapshots, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(market))
        };
        var stage2 = await db.JobRuns.AsNoTracking()
            .Where(job => job.Market == market && job.JobType == "stage2_analysis"
                && job.Status == "completed" && job.CompletedAt != null)
            .OrderByDescending(job => job.CompletedAt).ThenByDescending(job => job.Id)
            .Select(job => new SwingShadowStage2Dto(job.Id, job.WeekNumber, job.CompletedAt!.Value))
            .FirstOrDefaultAsync(ct);

        var scanners = ScannerCatalog.ForMarket(market)
            .Where(entry => !entry.ComingSoon && entry.Name != "NSE_CSS")
            .Select(entry => new SwingShadowScannerDto(entry.Name, scanHits.GetValueOrDefault(entry.Name), "unknown"))
            .ToArray();

        // The legacy tables do not attest bar finality or per-symbol no-hit coverage.
        // These diagnostics must not authorize prompt generation or entries.
        var blockers = new List<string>
        {
            "exchange_session_not_verified",
            "daily_bar_finality_unverified",
            "technical_scan_coverage_unverified",
            "fundamental_scan_coverage_unverified",
            stage2 is null ? "no_completed_stage2_run" : "stage2_run_not_pinned_to_session"
        };
        if (bars == 0) blockers.Add("no_usable_daily_bars");
        if (regime is null || !regime.Available || regime.IsIntraday
            || regime.ConditionAsOfDate != session || regime.BreadthAsOfDate != session)
            blockers.Add("final_session_regime_not_confirmed");

        return new SwingShadowReadinessDto(market, session, false, blockers, stage2, bars, scanners, regime);
    }

    private async Task<(int Bars, Dictionary<string, int> ScanHits, SwingShadowRegimeDto? Regime)>
        InspectMarketAsync<TBar, TScan, TRegime>(
            string market, DateOnly session, IQueryable<TBar> bars, IQueryable<TScan> scans,
            IQueryable<TRegime> regimes, CancellationToken ct)
        where TBar : Bar1DBase
        where TScan : TechnicalScannerResultBase
        where TRegime : RegimeSnapshotBase
    {
        var day = session.ToDateTime(TimeOnly.MinValue);
        var usableBars = await bars.AsNoTracking().CountAsync(bar => bar.BarDate == session
            && bar.Open > 0 && bar.High > 0 && bar.Low > 0 && bar.Close > 0 && bar.Volume >= 0
            && bar.High >= bar.Open && bar.High >= bar.Close && bar.Low <= bar.Open && bar.Low <= bar.Close, ct);

        var completedScans = db.JobRuns.Where(job =>
            job.Market == market && job.JobType == "scanner" && job.Status == "completed");
        var recordedHits = await scans.AsNoTracking().Where(hit => hit.ScanDate == day)
            .Join(completedScans, hit => hit.RunId, job => job.Id, (hit, _) => hit)
            .Select(hit => new { hit.ScannerName, hit.Symbol }).Distinct()
            .GroupBy(hit => hit.ScannerName)
            .Select(group => new { Name = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Name, row => row.Count, StringComparer.OrdinalIgnoreCase, ct);

        var regime = await regimes.AsNoTracking().Where(row => row.AsOfDate == session)
            .Select(row => new SwingShadowRegimeDto(
                row.Regime, row.Available, row.IsIntraday, row.ConditionAsOfDate, row.BreadthAsOfDate))
            .SingleOrDefaultAsync(ct);
        return (usableBars, recordedHits, regime);
    }
}
