namespace MarketEdge.Api.Models;

public sealed record SwingShadowReadinessDto(
    string Market,
    DateOnly Session,
    bool PrerequisitesReady,
    IReadOnlyList<string> Blockers,
    SwingShadowStage2Dto? LatestStage2Run,
    int UsableDailyBarRows,
    IReadOnlyList<SwingShadowScannerDto> Scanners,
    SwingShadowRegimeDto? Regime);

public sealed record SwingShadowStage2Dto(int RunId, string WeekNumber, DateTime CompletedAt);

public sealed record SwingShadowScannerDto(string Name, int RecordedHits, string Coverage);

public sealed record SwingShadowRegimeDto(
    string Label, bool Available, bool IsIntraday, DateOnly? ConditionAsOfDate, DateOnly? BreadthAsOfDate);
