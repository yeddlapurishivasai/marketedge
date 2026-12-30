using System.Text.Json.Serialization;

namespace MarketEdge.Api.Services.Scalping;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScalpSettings(int Version, Guid? AccountId, int Lots, Guid ModelId, int ModelVersion,
    decimal BudgetUsd, [property: JsonRequired] bool AutoStart, Guid[] DestinationIds);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SimulationRequest(Guid RequestId, DateOnly Date, int Version, Guid ModelId,
    int ModelVersion, decimal? BudgetUsd, bool SendTelegram, SimulationTopic[]? Topics = null);

public sealed record SimulationTopic(Guid Id, int Version, int BotVersion);

public enum ScalpControl { Start, Pause, Stop, Restart }

public sealed record ScalpDashboard(ScalpSettings? Settings, bool Running, bool Online, string? Blocker,
    string? DefaultAccount, ScalpRunView? Today, ScalpRunSummary[] History, DateTimeOffset? StopRequestedAt);
public sealed record ScalpRunSummary(Guid Id, DateOnly Date, DateTimeOffset CreatedAt, string Status,
    string Model, string Source, string? Error, int Minutes, decimal Points, decimal? Gross, decimal? Net,
    int Entries, int Priced, int Unsettled, decimal SpentUsd, bool SendTelegram, int Sent, int Pending, int Failed,
    string? RestartBlocker = null);
public sealed record ScalpDelivery(string Topic, int Thread, int Sent, int Pending, int Failed);
public sealed record ScalpPremium(string Symbol, DateOnly Expiry, decimal Strike, string Right, int Units,
    decimal Entry, decimal? Exit, string Basis);
public sealed record ScalpRunView(ScalpRunSummary Run, MinuteBar[] Bars, ScalpEvent[] Events,
    decimal? Cash, decimal LossLimit, decimal ProfitLimit, ScalpDelivery[] Deliveries, int? ScanCount,
    bool Reconstructed = false);
public sealed record ScalpEvent(DateTimeOffset At, string Kind, string Detail, string? Side = null,
    decimal? Price = null, decimal? Stop = null, decimal? Target = null, decimal? Points = null,
    decimal? Gross = null, decimal? Net = null, string? Message = null, decimal? Cash = null,
    DateTimeOffset? ObservedAt = null, string? Decision = null, bool? Reused = null, ScalpPremium? Premium = null,
    string? NotReviewed = null, DateTimeOffset? SignalAt = null);
