using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed class IndexFundamentalsService(MarketEdgeDbContext db, TimeProvider clock)
{
    public async Task<IndexFundamentalsResult> GetAsync(string indexCode, DateOnly? quarterEnd, CancellationToken ct,
        DateTimeOffset? cutoff = null)
    {
        if (indexCode is not ("NIFTY50" or "SENSEX"))
            throw new ArgumentException("Index must be NIFTY50 or SENSEX.");

        var now = cutoff?.UtcDateTime ?? clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now.AddMinutes(330));
        var latest = new DateOnly(today.Year, (today.Month - 1) / 3 * 3 + 1, 1).AddDays(-1);
        var quarter = quarterEnd ?? latest;
        if (quarter.Year < 2 || !IsQuarter(quarter) || quarter > latest)
            throw new ArgumentException("Choose a completed quarter ending in March, June, September or December.");
        var previous = quarter.AddYears(-1);
        var source = await db.IndexMembershipSources.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IndexCode == indexCode && (!cutoff.HasValue || x.LastAttemptAt <= now), ct);
        var snapshot = await db.IndexMemberships.AsNoTracking()
            .Where(x => x.IndexCode == indexCode && x.SnapshotDate <= today && x.CapturedAt <= now)
            .MaxAsync(x => (DateOnly?)x.SnapshotDate, ct);
        var members = await db.IndexMemberships.AsNoTracking()
            .Where(x => x.IndexCode == indexCode && x.SnapshotDate == snapshot && x.CapturedAt <= now)
            .OrderBy(x => x.CompanyName).ToListAsync(ct);
        if (members.Count != 0 && (members.Count != (indexCode == "NIFTY50" ? 50 : 30)
            || members.Where(x => x.StockId.HasValue).GroupBy(x => x.StockId).Any(g => g.Count() > 1)))
            throw new InvalidOperationException("Stored index membership is incomplete or duplicated. Refresh verified membership through fundamentals ingestion.");

        var ids = members.Where(x => x.StockId.HasValue).Select(x => x.StockId!.Value).ToArray();
        var periods = await db.StockQuarterlyFundamentals.AsNoTracking()
            .Where(x => ids.Contains(x.StockId) && x.QuarterEnd <= latest && x.CapturedAt <= now
                && (!cutoff.HasValue || (x.ReportedAt == null || x.ReportedAt <= today)
                    && (x.Revenue.HasValue || x.OperatingProfit.HasValue || x.NetProfit.HasValue)))
            .Select(x => x.QuarterEnd).Distinct().ToListAsync(ct);
        var quarters = periods.Where(IsQuarter).Append(latest).Append(quarter)
            .Distinct().OrderDescending().ToArray();
        if (cutoff.HasValue && quarterEnd is null && periods.Any(IsQuarter))
        {
            quarter = periods.Where(IsQuarter).Max();
            previous = quarter.AddYears(-1);
        }
        var financials = await db.StockQuarterlyFundamentals.AsNoTracking()
            .Where(x => ids.Contains(x.StockId) && (x.QuarterEnd == quarter || x.QuarterEnd == previous)
                && x.CapturedAt <= now && (!cutoff.HasValue || x.ReportedAt == null || x.ReportedAt <= today)).ToListAsync(ct);
        var caps = await db.IndianStockFundamentals.AsNoTracking()
            .Where(x => ids.Contains(x.StockId) && x.UpdatedAt <= now).ToDictionaryAsync(x => x.StockId, ct);
        var symbols = members.Where(x => x.Symbol is not null).Select(x => x.Symbol!).ToArray();
        var technicalCaps = (await db.IndianTickerTechnical.AsNoTracking()
            .Where(x => symbols.Contains(x.Ticker) && x.AsOfDate <= today && x.UpdatedAt <= now && x.MarketCap > 0)
            .GroupBy(x => x.Ticker).Select(g => g.OrderByDescending(x => x.AsOfDate)
                .ThenByDescending(x => x.UpdatedAt).First()).ToListAsync(ct))
            .ToDictionary(x => x.Ticker, StringComparer.OrdinalIgnoreCase);
        var pairs = new List<(StockQuarterlyFundamentals Current, StockQuarterlyFundamentals? Previous)>();
        var companies = new List<IndexFundamentalCompany>();
        foreach (var member in members)
        {
            var current = financials.Where(x => x.StockId == member.StockId && x.QuarterEnd == quarter
                    && x.ReportingBasis is "consolidated" or "standalone" && HasResult(x))
                .OrderBy(x => x.ReportingBasis == "consolidated" ? 0 : 1).FirstOrDefault();
            var prior = current is null ? null : financials.FirstOrDefault(x =>
                x.StockId == current.StockId && x.QuarterEnd == previous
                && x.ReportingBasis == current.ReportingBasis && x.Source == current.Source && HasResult(x));
            if (current is not null) pairs.Add((current, prior));
            var cap = member.StockId is int id ? caps.GetValueOrDefault(id) : null;
            var technicalCap = member.Symbol is null ? null : technicalCaps.GetValueOrDefault(member.Symbol);
            var useTechnicalCap = technicalCap is not null && (cap?.MarketCap is not > 0
                || technicalCap.UpdatedAt >= cap.UpdatedAt);
            decimal? marketCap = useTechnicalCap ? technicalCap!.MarketCap : cap?.MarketCap is > 0 ? cap.MarketCap : null;
            DateTime? capAsOf = useTechnicalCap ? technicalCap!.UpdatedAt : marketCap.HasValue ? cap!.UpdatedAt : null;
            bool? growing = current?.NetProfit is decimal pat && prior?.NetProfit is decimal oldPat
                ? pat > 0 && pat > oldPat : null;
            companies.Add(new(member.Isin, member.Symbol, member.CompanyName,
                member.StockId is null ? "unmapped" : current is null ? "not-reported" : "reported",
                current?.ReportedAt is DateOnly reported && reported >= quarter && reported <= today ? reported : null,
                current?.ReportingBasis, current?.Source, current?.SourceUrl, current?.CapturedAt,
                Growth(current?.Revenue, prior?.Revenue), Growth(current?.OperatingProfit, prior?.OperatingProfit),
                Growth(current?.NetProfit, prior?.NetProfit), Growth(current?.Eps, prior?.Eps),
                growing, marketCap, Utc(capAsOf)));
        }
        var total = members.Count;
        var countGrowing = companies.Count(x => x.Growing == true);
        var eps = companies.Where(x => x.Eps.Value.HasValue).Select(x => x.Eps.Value!.Value).Order().ToArray();
        decimal? medianEps = eps.Length == 0 ? null : eps.Length % 2 == 1
            ? eps[eps.Length / 2] : (eps[eps.Length / 2 - 1] + eps[eps.Length / 2]) / 2;
        var summary = new IndexFundamentalsSummary(total, pairs.Count, Percent(pairs.Count, total),
            countGrowing, companies.Count(x => x.Growing is null), Percent(countGrowing, total),
            Aggregate(pairs, x => x.Revenue), Aggregate(pairs, x => x.OperatingProfit),
            Aggregate(pairs, x => x.NetProfit),
            new(medianEps, eps.Length, companies.Sum(x => x.Eps.NegativeBases)));
        var warnings = new List<string>();
        var status = total == 0 ? "unavailable" : source?.LastError is not null ? "refresh-failed"
            : snapshot < today.AddDays(-7) ? "stale" : "available";
        if (total == 0) warnings.Add("Verified membership is unavailable. Publish the options schema and run India fundamentals ingestion.");
        if (source?.LastError is not null) warnings.Add("Membership refresh failed; retained membership is dated and may not reflect current composition.");
        if (status == "stale") warnings.Add("Membership was last captured more than seven days ago. Refresh before relying on current composition.");
        if (companies.Any(x => x.Status == "unmapped")) warnings.Add("Some verified constituents are not mapped to the stock catalogue; they remain in all-member counts.");
        if (pairs.Count < total) warnings.Add("Not all constituents have reported results for the selected quarter.");
        var schedule = await db.FundamentalsSchedules.AsNoTracking().SingleOrDefaultAsync(x => x.Market == "india", ct);
        var refreshJobs = db.JobRuns.AsNoTracking().Where(x => x.JobType == IngestionService.FundamentalsJobType
            && x.Market == "india" && x.Parameters != null
            && x.Parameters.Contains("\"indexFundamentalsRefresh\":\"fresh-v1\""));
        var lastRun = await refreshJobs.OrderByDescending(x => x.Id)
            .Select(x => new { x.Status, x.CompletedAt }).FirstOrDefaultAsync(ct);
        var lastSuccess = await refreshJobs.Where(x => x.Status == "completed")
            .MaxAsync(x => x.CompletedAt, ct);
        var refresh = new IndexFundamentalsRefresh(schedule?.Enabled == true, schedule?.HourLocal ?? 20,
            lastRun?.Status ?? "not-run", Utc(lastRun?.CompletedAt), Utc(lastSuccess));
        return new(indexCode, quarter, previous, quarters, status, snapshot,
            members.Count == 0 ? null : members.Max(x => x.CapturedAt), source?.LastAttemptAt,
            source?.LastError, members.Select(x => x.SourceUrl).Distinct().ToArray(), summary, companies, warnings, refresh);
    }

    private static bool IsQuarter(DateOnly date) => date.Month is 3 or 6 or 9 or 12
        && date.Day == DateTime.DaysInMonth(date.Year, date.Month);
    private static bool HasResult(StockQuarterlyFundamentals row) =>
        row.Revenue.HasValue || row.OperatingProfit.HasValue || row.NetProfit.HasValue;
    private static decimal? Percent(int count, int total) => total == 0 ? null : 100m * count / total;
    private static DateTime? Utc(DateTime? value) => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;
    private static FundamentalGrowth Growth(decimal? current, decimal? previous) =>
        new(current.HasValue && previous is not null and not 0
            ? decimal.Round((current.Value - previous.Value) / Math.Abs(previous.Value) * 100, 4) : null,
            current.HasValue && previous is not null and not 0 ? 1 : 0,
            current.HasValue && previous is < 0 ? 1 : 0, current, previous);

    private static FundamentalGrowth Aggregate(
        IEnumerable<(StockQuarterlyFundamentals Current, StockQuarterlyFundamentals? Previous)> rows,
        Func<StockQuarterlyFundamentals, decimal?> metric)
    {
        var matched = rows.Where(x => x.Previous is not null && metric(x.Current).HasValue
            && metric(x.Previous).HasValue).ToArray();
        if (matched.Length == 0) return new(null, 0, 0);
        var value = Growth(matched.Sum(x => metric(x.Current)), matched.Sum(x => metric(x.Previous!)));
        return value with { Comparable = matched.Length, NegativeBases = matched.Count(x => metric(x.Previous!) < 0) };
    }
}
