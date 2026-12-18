using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed class IndexTechnicalsService(MarketEdgeDbContext db, TimeProvider clock)
{
    public async Task<IndexTechnicalsResult> GetAsync(string indexCode, string range, CancellationToken ct,
        DateTimeOffset? knownAt = null)
    {
        if (indexCode is not ("NIFTY50" or "SENSEX"))
            throw new ArgumentException("Index must be NIFTY50 or SENSEX.");
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = knownAt?.UtcDateTime ?? now;
        if (cutoff <= DateTime.UnixEpoch || cutoff > now)
            throw new ArgumentException("Known-at timestamp must be after the Unix epoch and no later than now.");
        var today = DateOnly.FromDateTime(cutoff.AddMinutes(330));
        DateOnly? from = range switch
        {
            "all" => null,
            "1m" => today.AddMonths(-1),
            "3m" => today.AddMonths(-3),
            "6m" => today.AddMonths(-6),
            "1y" => today.AddYears(-1),
            _ => throw new ArgumentException("Range must be all, 1m, 3m, 6m or 1y.")
        };
        var eligible = db.IndexValuationObservations.AsNoTracking().Where(x => x.IndexCode == indexCode
            && x.TradeDate <= today && x.CapturedAt > DateTime.UnixEpoch && x.CapturedAt <= cutoff);
        var records = await eligible.GroupBy(x => x.TradeDate)
            .Select(g => g.OrderByDescending(x => x.CapturedAt).First())
            .ToListAsync(ct);
        var ordered = records.OrderBy(x => x.TradeDate).ToArray();
        var latest = ordered.LastOrDefault();
        var historyFrom = ordered.Length == 0 ? (DateOnly?)null : ordered[0].TradeDate;
        var chartFrom = from ?? historyFrom ?? today;
        var window = ordered.Where(x => x.TradeDate >= chartFrom).ToArray();
        var points = window.Select(x => new IndexPePoint(x.TradeDate, x.Pe, x.UnavailableReason,
            x.Close, x.CapturedAt, x.SourceUrl)).ToArray();
        var source = knownAt.HasValue ? null : await db.IndexPeSources.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IndexCode == indexCode, ct);
        var checkedAt = source?.LastSuccessAt is DateTime check && check > DateTime.UnixEpoch && check <= now
            ? check : (DateTime?)null;
        var warnings = new List<string>();
        var status = latest is null ? "unavailable"
            : knownAt.HasValue ? "historical"
            : !string.IsNullOrWhiteSpace(source?.LastError) ? "refresh-failed"
            : latest.Pe is null ? "unavailable"
            : checkedAt is null ? "unverified"
            : latest.TradeDate < today.AddDays(-7) || checkedAt < now.AddDays(-7) ? "stale" : "ready";
        if (!string.IsNullOrWhiteSpace(source?.LastError))
            warnings.Add("The latest official P/E refresh failed. Earlier observations are retained.");
        if (latest is null) warnings.Add("No official index P/E is stored yet. The nightly index-data job captures it.");
        else if (latest.Pe is null) warnings.Add(latest.UnavailableReason ?? "The publisher did not provide a usable P/E for the latest date.");
        if (status == "unverified") warnings.Add("No valid successful source check is recorded for the stored observations.");
        if (status == "stale") warnings.Add("The latest observation or successful check is more than seven days old.");
        if (points.Length == 0) warnings.Add("No observations are available in the selected chart period.");
        if (window.Any(x => x.Close is null))
            warnings.Add("Some older P/E captures have no contemporaneously captured index close. Their closing levels are unavailable, not backdated from later downloads.");
        if (knownAt.HasValue)
            warnings.Add("As-known history uses MarketEdge capture times, not assumed publication times. Later backfills and corrections are excluded.");
        return new(indexCode, range, chartFrom, today, latest?.Pe, latest?.TradeDate, latest?.CapturedAt,
            latest?.SourceUrl ?? source?.SourceUrl, status, checkedAt,
            source?.LastError, historyFrom, points, warnings, latest?.Close, cutoff);
    }
}
