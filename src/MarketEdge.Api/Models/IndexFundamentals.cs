using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Models;

[Table("IndexMembershipSources", Schema = "options")]
public sealed class IndexMembershipSource
{
    [Key, MaxLength(20)] public string IndexCode { get; set; } = "";
    public DateTime LastAttemptAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    [MaxLength(2000)] public string? LastError { get; set; }
}

[Table("IndexMembershipHistory", Schema = "options")]
[PrimaryKey(nameof(IndexCode), nameof(SnapshotDate), nameof(Isin))]
public sealed class IndexMembership
{
    [MaxLength(20)] public string IndexCode { get; set; } = "";
    public DateOnly SnapshotDate { get; set; }
    [MaxLength(12)] public string Isin { get; set; } = "";
    [MaxLength(100)] public string? Symbol { get; set; }
    [MaxLength(300)] public string CompanyName { get; set; } = "";
    public int? StockId { get; set; }
    [MaxLength(500)] public string SourceUrl { get; set; } = "";
    public DateTime CapturedAt { get; set; }
}

[Table("StockQuarterlyFundamentals", Schema = "options")]
[PrimaryKey(nameof(StockId), nameof(QuarterEnd), nameof(ReportingBasis))]
public sealed class StockQuarterlyFundamentals
{
    public int StockId { get; set; }
    public DateOnly QuarterEnd { get; set; }
    [MaxLength(20)] public string ReportingBasis { get; set; } = "";
    [Precision(28, 4)] public decimal? Revenue { get; set; }
    [Precision(28, 4)] public decimal? OperatingProfit { get; set; }
    [Precision(28, 4)] public decimal? NetProfit { get; set; }
    [Precision(20, 6)] public decimal? Eps { get; set; }
    public DateOnly? ReportedAt { get; set; }
    [MaxLength(40)] public string Source { get; set; } = "";
    [MaxLength(500)] public string SourceUrl { get; set; } = "";
    public DateTime CapturedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed record FundamentalGrowth(decimal? Value, int Comparable, int NegativeBases,
    decimal? CurrentValue = null, decimal? PreviousValue = null);

public sealed record IndexFundamentalsRefresh(bool Enabled, int HourIst, string Status,
    DateTime? CompletedAt, DateTime? LastSuccessfulAt);

public sealed record IndexFundamentalCompany(
    string Isin, string? Symbol, string CompanyName, string Status, DateOnly? ReportedAt,
    string? ReportingBasis, string? Source, string? SourceUrl, DateTime? CapturedAt,
    FundamentalGrowth Sales, FundamentalGrowth OperatingProfit, FundamentalGrowth Pat,
    FundamentalGrowth Eps, bool? Growing, decimal? MarketCap, DateTime? MarketCapAsOf);

public sealed record IndexFundamentalsSummary(
    int Total, int Reported, decimal? ReportedPct, int Growing, int GrowthUnknown,
    decimal? GrowingPct, FundamentalGrowth Sales, FundamentalGrowth OperatingProfit,
    FundamentalGrowth Pat, FundamentalGrowth Eps);

public sealed record IndexFundamentalsResult(
    string IndexCode, DateOnly QuarterEnd, DateOnly ComparisonQuarterEnd,
    IReadOnlyList<DateOnly> Quarters, string MembershipStatus, DateOnly? MembershipAsOf,
    DateTime? MembershipCapturedAt, DateTime? LastAttemptAt, string? MembershipError,
    IReadOnlyList<string> MembershipSources, IndexFundamentalsSummary Summary,
    IReadOnlyList<IndexFundamentalCompany> Companies, IReadOnlyList<string> Warnings,
    IndexFundamentalsRefresh? Refresh = null);
