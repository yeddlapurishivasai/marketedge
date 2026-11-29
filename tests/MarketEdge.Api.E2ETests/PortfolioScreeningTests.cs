using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioScreeningTests
{
    private static JsonElement Json(object value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void ScreenMetricsUseCompletedDataAndKeepMissingEvidenceNull()
    {
        var first = new DateOnly(2024, 1, 1);
        var complete = first.AddDays(20);
        var bars = Enumerable.Range(0, 22).Select(i => new SwingPortfolioContextService.RawBar(
            first.AddDays(i), 100, i < 16 ? 105 : i == 21 ? 250 : 101, i < 16 ? 95 : 99, i == 21 ? 220 : 100,
            i < 20 ? 100 : i == 20 ? 200 : 5000)).ToArray();
        SwingPortfolioNearBreakout Pivot(int id, DateOnly day, decimal pivot) =>
            new(id, "long", day, 100, pivot, 0, null, false, 1);
        var raw = new SwingPortfolioContextService.RawCandidate("ABC", "Test", "Test",
            new(1, "2024-W01", "reentry", 2, 72, 1, null, "improving", "accumulating", 0.67m),
            bars, [], null, [], [Pivot(1, complete.AddDays(1), 100.1m), Pivot(2, complete, 104)], null);
        var row = SwingPortfolioContextService.Project(raw, complete.AddDays(1), true) with
        {
            SwingLowEvidence = [new("confirmed", complete.AddDays(-3), complete.AddDays(-1), 92),
                new("future", complete.AddDays(-1), complete.AddDays(1), 99)]
        };
        var s = Json(PortfolioService.ScreenRow(row));
        Assert.Equal(complete, s.GetProperty("completedBarSession").Deserialize<DateOnly>());
        Assert.Equal(0m, s.GetProperty("ema10ExtensionPct").GetDecimal());
        Assert.Equal(4m, s.GetProperty("pivotDistancePct").GetDecimal());
        Assert.Equal(8m, s.GetProperty("stopDistancePct").GetDecimal());
        Assert.Equal(0.2m, s.GetProperty("rangeContraction").GetDecimal());
        Assert.Equal(2m, s.GetProperty("relVolume").GetDecimal());
        Assert.Equal("accumulating", s.GetProperty("adClassification").GetString());
        Assert.False(s.TryGetProperty("dailyCandles", out _));
        bars[19] = bars[19] with { Close = null };
        var partial = Json(PortfolioService.ScreenRow(SwingPortfolioContextService.Project(raw with { NearBreakout = [] },
            complete.AddDays(1), true)));
        foreach (var field in new[] { "ema10ExtensionPct", "pivotDistancePct", "stopDistancePct", "rangeContraction", "relVolume" })
            Assert.Equal(JsonValueKind.Null, partial.GetProperty(field).ValueKind);
    }

    [PortfolioSqlFact]
    public async Task ScreenAndPublishScopeTheEntireUniverseUnderOneAuthorizedSnapshot()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var open = new DateTimeOffset(2021, 6, 1, 13, 30, 0, TimeSpan.Zero);
        fixture.Clock.Now = open.AddHours(7);
        var asOf = DateOnly.FromDateTime(open.Date);
        var target = asOf.AddDays(1);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('stage2_analysis', 'us', '2021-W21', 'completed','2021-05-28T15:00:00','2021-05-28T15:20:00');
            DECLARE @stage int = SCOPE_IDENTITY();
            INSERT dbo.USStageAnalysisResults (RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2,RSScore)
            SELECT @stage,'2021-W21',CONCAT('SCREEN',RIGHT(CONCAT('00',value),3)),'Test',1,'Test',1,200-value
                FROM GENERATE_SERIES(1,155);
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('scanner','us','2021-W22','completed','2021-06-01T20:01:00','2021-06-01T20:10:00');
            DECLARE @scan int = SCOPE_IDENTITY();
            INSERT dbo.USTechnicalScannerResults (RunId,ScannerName,ScanDate,Symbol,CreatedAt)
                SELECT @scan,'US_SETUP','2021-06-01',Symbol,'2021-06-01T20:05:00'
                FROM dbo.USStageAnalysisResults WHERE RunId=@stage;
            INSERT dbo.USTickers (Ticker) VALUES ('SCREEN155');
            INSERT dbo.USBars1D (Ticker,BarDate,[Open],High,Low,[Close],Volume)
                SELECT 'SCREEN155',d,100,103,l,100,100 FROM (VALUES
                ('2021-05-24',98),('2021-05-25',98),('2021-05-26',95),('2021-05-27',98),('2021-06-01',98)) b(d,l);
            """);
        foreach (var day in Enumerable.Range(0, 20).Select(i => open.AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
            db.Add(new PortfolioExchangeSession("us", DateOnly.FromDateTime(day.Date), day,
                day.AddHours(6.5), "screen fixture", open.AddDays(-2)));
        await db.SaveChangesAsync();
        var service = new PortfolioService(db, fixture.Clock);
        var source = new SwingPortfolioContextService(db);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var id = (await service.CreateAsync(owner, new("Screen test", "us", 10000, "Prefer a narrow base.", "fixture"), default)).Id;
        await service.SetGrantAsync(owner, id, planner.PrincipalId, new(true, false), default);
        Task<object> Screen() => service.PlanningScreenAsync(planner, id, source, default, asOf);
        var revision = await db.Set<PaperPortfolio>().Where(p => p.Id == id).Select(p => p.Revision).SingleAsync();
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.PlanningScreenAsync(owner, id, source, default, asOf))).Status);
        var screen = Json(await Screen());
        Assert.Equal(155, screen.GetProperty("eligibleCount").GetInt32());
        Assert.Equal(155, screen.GetProperty("candidates").GetArrayLength());
        Assert.False(screen.TryGetProperty("currentWatchlist", out _));
        var brief = screen.GetProperty("portfolioBrief");
        Assert.Equal(5, brief.EnumerateObject().Count());
        Assert.Equal("Prefer a narrow base.", brief.GetProperty("preferences").GetString());
        Assert.Equal("USD", brief.GetProperty("currency").GetString());
        Assert.Equal(10000m, brief.GetProperty("cash").GetDecimal());
        Assert.Equal(0, brief.GetProperty("openSwingPositions").GetInt32());
        Assert.Equal(3, brief.GetProperty("maxOpenSwingPositions").GetInt32());
        var snapshot = screen.GetProperty("snapshotId").GetString()!;
        Task<object> Deep(params string[] tickers) =>
            service.PlanningFinalistsAsync(planner, id, new(snapshot, tickers), source, default, asOf);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Deep("SCREEN155"))).Status);
        Assert.Equal(revision, await db.Set<PaperPortfolio>().Where(p => p.Id == id).Select(p => p.Revision).SingleAsync());
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == id));
        await service.ReserveWatchlistBudgetAsync(planner, id, new(snapshot, target), source, default, asOf);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => Deep("SCREEN156"))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => Deep("SCREEN155", "SCREEN155"))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() =>
            Deep(Enumerable.Range(1,11).Select(i => $"SCREEN{i:D3}").ToArray()))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.PlanningFinalistsAsync(planner, id, new(snapshot, []), source, default))).Status);
        // A change elsewhere in the source invalidates the pair even when the caller's finalist is unchanged.
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET RSScore=RSScore+1 WHERE Symbol='SCREEN001'");
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Deep("SCREEN155"))).Status);
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.USStageAnalysisResults SET RSScore=RSScore-1 WHERE Symbol='SCREEN001'");
        Assert.Empty(Json(await Deep()).GetProperty("candidates").EnumerateArray());
        var deep = Json(await Deep("SCREEN155", "SCREEN001"));
        Assert.False(deep.TryGetProperty("currentWatchlist", out _));
        var rows = deep.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(["SCREEN155", "SCREEN001"], rows.Select(c => c.GetProperty("ticker").GetString()));
        Assert.Equal(5, rows[0].GetProperty("dailyCandles").GetArrayLength());
        var stop = Assert.Single(rows[0].GetProperty("confirmedSwingLows").EnumerateObject()).Name;
        var pick = new PortfolioPick("SCREEN155", 70, "Breakout confirmed.", 102, 103, stop, 1,
            new("Range tightened.", "Wait for reclaim.", "Below the base.", "Closest pivot."));
        Task<PortfolioPlanResult> Submit(string[] finalists, params PortfolioPick[] picks) =>
            service.SubmitFinalistsAsync(planner, id, new(snapshot, finalists, new(snapshot, id, target, picks)),
                source, default, asOf);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(["SCREEN001"], pick))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => Submit(["SCREEN155","NOPE"], pick))).Status);
        Assert.False(await db.Set<PortfolioPlan>().AnyAsync(p => p.PortfolioId == id));
        var receipt = await Submit(["SCREEN155"], pick);
        Assert.True(receipt.Created);
        Assert.Equal(["SCREEN155"], receipt.Tickers);
        var replay = await Submit(["SCREEN155"], pick);
        Assert.False(replay.Created);
        Assert.Equal(receipt.PlanId, replay.PlanId);
        Assert.False(Json(await Deep("SCREEN155")).GetProperty("acceptedPlan").GetProperty("created").GetBoolean());
        Assert.False(Json(await Screen()).TryGetProperty("candidates", out _));

        // Before the fixture's technical hits exist there is nothing to send to a model.
        fixture.Clock.Now = open.AddHours(6.5).AddMinutes(1);
        var emptyId = (await service.CreateAsync(owner, new("Empty screen", "us", 10000, null, "fixture"), default)).Id;
        await service.SetGrantAsync(owner, emptyId, planner.PrincipalId, new(true, false), default);
        var empty = Json(await service.PlanningScreenAsync(planner, emptyId, source, default, asOf));
        Assert.Equal(0, empty.GetProperty("eligibleCount").GetInt32());
        var emptySnapshot = empty.GetProperty("snapshotId").GetString();
        var noPicks = new PlanningFinalistSelectionRequest(emptySnapshot, [], new(emptySnapshot, emptyId, target, []));
        var noCost = await service.SubmitFinalistsAsync(planner, emptyId, noPicks, source, default, asOf);
        Assert.True(noCost.Created);
        Assert.Empty(noCost.Tickers);
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == emptyId));
    }
}
