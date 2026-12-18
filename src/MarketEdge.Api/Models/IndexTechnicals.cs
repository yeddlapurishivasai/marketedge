using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Models;

[Table("IndexPeHistory", Schema = "options")]
[PrimaryKey(nameof(IndexCode), nameof(TradeDate))]
public sealed class IndexPeObservation
{
    [MaxLength(20)] public string IndexCode { get; set; } = "";
    public DateOnly TradeDate { get; set; }
    [Precision(18, 6)] public decimal? Pe { get; set; }
    [MaxLength(200)] public string? UnavailableReason { get; set; }
    [MaxLength(500)] public string SourceUrl { get; set; } = "";
    public DateTime CapturedAt { get; set; }
}

[Table("IndexPeSources", Schema = "options")]
public sealed class IndexPeSource
{
    [Key, MaxLength(20)] public string IndexCode { get; set; } = "";
    public DateTime LastAttemptAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    [MaxLength(2000)] public string? LastError { get; set; }
    [MaxLength(500)] public string SourceUrl { get; set; } = "";
}

[Table("IndexValuationObservations", Schema = "options")]
[PrimaryKey(nameof(IndexCode), nameof(TradeDate), nameof(CapturedAt))]
public sealed class IndexValuationObservation
{
    [MaxLength(20)] public string IndexCode { get; set; } = "";
    public DateOnly TradeDate { get; set; }
    public DateTime CapturedAt { get; set; }
    [Precision(18, 6)] public decimal? Pe { get; set; }
    [MaxLength(200)] public string? UnavailableReason { get; set; }
    [Precision(20, 6)] public decimal? Close { get; set; }
    [MaxLength(500)] public string SourceUrl { get; set; } = "";
}

public sealed record IndexPePoint(DateOnly Date, decimal? Pe, string? UnavailableReason,
    decimal? Close, DateTime CapturedAt, string SourceUrl);

public sealed record IndexTechnicalsResult(
    string IndexCode, string Range, DateOnly From, DateOnly To,
    decimal? LatestPe, DateOnly? AsOf, DateTime? CapturedAt,
    string? SourceUrl, string Status, DateTime? LastCheckedAt,
    string? LastError, DateOnly? HistoryFrom,
    IReadOnlyList<IndexPePoint> Points, IReadOnlyList<string> Warnings,
    decimal? LatestClose, DateTime KnownAt);
