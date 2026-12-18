using System.Data.Common;
using System.Text.RegularExpressions;
using MarketEdge.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

internal static class IndexPricingInputs
{
    private const int BillDays = 14;
    private const int YieldDays = 7;
    private const string Bill = "INR91D";

    internal sealed record Observation(string Series, DateOnly ObservationDate, DateTime CapturedAt,
        decimal? PercentValue, string SourceUrl);

    internal static async Task<OptionsSettings> ResolveAsync(MarketEdgeDbContext db, OptionsSettings configured,
        string indexCode, DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime(cutoff.ToOffset(KiteRead.Ist).Date);
        var result = configured.Copy();
        result.PricingAsOf = null;
        result.RiskFreeRate = result.DividendYield = null;
        if (indexCode is not ("NIFTY50" or "SENSEX"))
        {
            result.PricingSource = "Unsupported pricing index.";
            return result;
        }

        // Overrides are already continuous annual fractions, supplied as a complete index-specific pair.
        if (indexCode.Equals(configured.PricingOverrideIndex, StringComparison.OrdinalIgnoreCase)
            && configured.PricingOverrideAsOf is { } day && today.DayNumber - day.DayNumber is >= 0 and <= YieldDays
            && configured.RiskFreeRate is >= -0.05m and <= 1m && configured.DividendYield is >= 0m and <= 1m)
        {
            result.RiskFreeRate = configured.RiskFreeRate;
            result.DividendYield = configured.DividendYield;
            result.PricingAsOf = day;
            result.PricingSource = $"{indexCode} dated override (continuous)";
            return result;
        }

        result.PricingSource = "Public pricing history unavailable; no valid dated override.";
        if (!db.Database.IsRelational()) return result;
        try
        {
            var rows = await db.Database.SqlQuery<Observation>($"""
                SELECT [Series], [ObservationDate], [CapturedAt], [PercentValue], [SourceUrl]
                FROM [options].[IndexPricingObservations]
                WHERE [Series] IN ({Bill}, {indexCode}) AND [CapturedAt] <= {cutoff.UtcDateTime}
                  AND [ObservationDate] BETWEEN {today.AddDays(-BillDays)} AND {today}
                """).ToListAsync(ct);
            ApplyPublic(result, indexCode, cutoff, rows);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            result.PricingSource = "Public pricing history unavailable. Check the pricing schema and database connection.";
        }
        return result;
    }

    private static void ApplyPublic(OptionsSettings result, string indexCode, DateTimeOffset cutoff,
        IReadOnlyList<Observation> rows)
    {
        var today = DateOnly.FromDateTime(cutoff.ToOffset(KiteRead.Ist).Date);
        // Validate the latest knowable revision, not the last non-null value before a withdrawal.
        Observation? Latest(string series, int days) => rows
            .Where(o => o.Series == series && o.CapturedAt <= cutoff.UtcDateTime
                && o.ObservationDate <= today && o.ObservationDate >= today.AddDays(-days))
            .OrderByDescending(o => o.ObservationDate).ThenByDescending(o => o.CapturedAt).FirstOrDefault();

        var bill = Latest(Bill, BillDays);
        var dividend = Latest(indexCode, YieldDays);
        if (bill?.PercentValue is not (>= 0 and <= 100) || !Regex.IsMatch(bill.SourceUrl,
                @"\Ahttps://www\.rbi\.org\.in/Scripts/BS_PressReleaseDisplay\.aspx\?prid=[1-9][0-9]{0,9}\z"))
        {
            result.PricingSource = "RBI 91-day cut-off YTM missing, unverified or stale.";
            return;
        }
        var archive = indexCode == "NIFTY50"
            ? "https://nsearchives.nseindia.com/content/indices/ind_close_all_"
            : "https://www.bseindia.com/Downloads/AllIndices/AllIndices_";
        if (dividend?.PercentValue is not (>= 0 and <= 100)
            || dividend.SourceUrl != FormattableString.Invariant($"{archive}{dividend.ObservationDate:ddMMyyyy}.csv"))
        {
            result.PricingSource = $"{indexCode} Div Yield missing, unverified or stale.";
            return;
        }

        // RBI reports a simple ACT/365 YTM; the trailing dividend is an annual effective yield proxy.
        const double tenor = 91d / 365;
        result.RiskFreeRate = (decimal)(Math.Log(1 + (double)bill.PercentValue.Value / 100 * tenor) / tenor);
        result.DividendYield = (decimal)Math.Log(1 + (double)dividend.PercentValue.Value / 100);
        result.PricingAsOf = bill.ObservationDate < dividend.ObservationDate ? bill.ObservationDate : dividend.ObservationDate;
        result.PricingSource = FormattableString.Invariant(
            $"RBI 91-day cut-off YTM {bill.ObservationDate:yyyy-MM-dd}; {indexCode} Div Yield {dividend.ObservationDate:yyyy-MM-dd}");
    }
}
