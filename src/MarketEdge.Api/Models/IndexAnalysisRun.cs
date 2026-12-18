using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Models;

[Table("IndexAnalysisRuns", Schema = "options")]
[Index(nameof(UserKey), nameof(RequestId), IsUnique = true)]
public sealed class IndexAnalysisRun
{
    public long Id { get; set; }
    [MaxLength(200)] public string UserKey { get; set; } = "";
    public Guid RequestId { get; set; }
    [MaxLength(20)] public string IndexCode { get; set; } = "";
    [MaxLength(2)] public string Slot { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    [ConcurrencyCheck, MaxLength(12)] public string Status { get; set; } = "running";
    public string? PredictionJson { get; set; }
}
