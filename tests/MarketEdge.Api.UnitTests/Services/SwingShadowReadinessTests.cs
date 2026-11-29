using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace MarketEdge.Api.UnitTests.Services;

public class SwingShadowReadinessTests
{
    private static readonly DateOnly Session = new(2026, 11, 25);
    private static readonly DateTime Day = Session.ToDateTime(TimeOnly.MinValue);

    [Fact]
    public async Task LegacyEvidenceIsReportedWithoutAuthorizingPlanning()
    {
        await using var db = DbContextFactory.Create();
        db.JobRuns.AddRange(
            new JobRun { Id = 1, Market = "india", JobType = "scanner", Status = "completed" },
            new JobRun { Id = 2, Market = "india", JobType = "scanner", Status = "failed" },
            new JobRun { Id = 3, Market = "us", JobType = "scanner", Status = "completed" },
            new JobRun { Id = 4, Market = "india", JobType = "stage2_analysis", Status = "completed",
                WeekNumber = "2026-W48", CompletedAt = Day },
            new JobRun { Id = 5, Market = "india", JobType = "stage2_analysis", Status = "failed",
                CompletedAt = Day.AddHours(1) });
        db.IndianBars1D.AddRange(
            new IndianBar1D { Ticker = "ABC", BarDate = Session, Open = 10, High = 12, Low = 9, Close = 11, Volume = 100 },
            new IndianBar1D { Ticker = "BAD", BarDate = Session, Open = 10, High = 9, Low = 8, Close = 11, Volume = 100 },
            new IndianBar1D { Ticker = "OLD", BarDate = Session.AddDays(-1), Open = 10, High = 12, Low = 9, Close = 11, Volume = 100 });
        db.IndianTechnicalScannerResults.AddRange(
            new IndianTechnicalScannerResult { RunId = 1, ScannerName = "NSE_SETUP", ScanDate = Day, Symbol = "ABC" },
            new IndianTechnicalScannerResult { RunId = 1, ScannerName = "NSE_SETUP", ScanDate = Day, Symbol = "ABC" },
            new IndianTechnicalScannerResult { RunId = 2, ScannerName = "NSE_SETUP", ScanDate = Day, Symbol = "FAILED" },
            new IndianTechnicalScannerResult { RunId = 3, ScannerName = "NSE_SETUP", ScanDate = Day, Symbol = "US" },
            new IndianTechnicalScannerResult { RunId = 1, ScannerName = "NSE_SETUP", ScanDate = Day.AddDays(-1), Symbol = "OLD" });
        db.IndianRegimeSnapshots.Add(new IndianRegimeSnapshot
        {
            AsOfDate = Session, Regime = "RiskOn", Available = true, IsIntraday = true,
            ConditionAsOfDate = Session, BreadthAsOfDate = Session
        });
        await db.SaveChangesAsync();

        var result = await new SwingShadowReadinessService(db).InspectAsync("india", Session, default);

        Assert.False(result.PrerequisitesReady);
        Assert.Equal(1, result.UsableDailyBarRows);
        Assert.Equal(4, result.LatestStage2Run!.RunId);
        Assert.Contains("stage2_run_not_pinned_to_session", result.Blockers);
        Assert.Contains("daily_bar_finality_unverified", result.Blockers);
        Assert.Contains("final_session_regime_not_confirmed", result.Blockers);
        Assert.Equal(new SwingShadowScannerDto("NSE_SETUP", 1, "unknown"), result.Scanners.Single(row => row.Name == "NSE_SETUP"));
        Assert.Equal(new SwingShadowScannerDto("NSE_WEEKLY_SETUP", 0, "unknown"),
            result.Scanners.Single(row => row.Name == "NSE_WEEKLY_SETUP"));
        Assert.DoesNotContain(result.Scanners, row => row.Name is "NSE_CSS" or "NSE_EPISODIC_PIVOT");
    }

    [Fact]
    public async Task UsDiagnosticsDoNotUseIndianRowsOrLookAheadToAnotherSession()
    {
        await using var db = DbContextFactory.Create();
        db.IndianBars1D.Add(new IndianBar1D
            { Ticker = "ABC", BarDate = Session, Open = 10, High = 12, Low = 9, Close = 11, Volume = 100 });
        db.USRegimeSnapshots.Add(new USRegimeSnapshot
            { AsOfDate = Session.AddDays(1), Regime = "RiskOn", Available = true });
        await db.SaveChangesAsync();

        var result = await new SwingShadowReadinessService(db).InspectAsync("us", Session, default);

        Assert.False(result.PrerequisitesReady);
        Assert.Equal(0, result.UsableDailyBarRows);
        Assert.Null(result.Regime);
        Assert.Null(result.LatestStage2Run);
        Assert.Contains("no_usable_daily_bars", result.Blockers);
        Assert.Contains("no_completed_stage2_run", result.Blockers);
        Assert.All(result.Scanners, scanner => Assert.Equal("unknown", scanner.Coverage));
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    public async Task DiagnosticsRequireDevelopmentAndExplicitOptIn(string environment, bool enabled)
    {
        await using var db = DbContextFactory.Create();
        var result = await Controller(db, environment, enabled).GetReadiness("us", Session, default);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task EnabledDiagnosticsRequireAMarketAndSessionAndReturnReadiness()
    {
        await using var db = DbContextFactory.Create();
        var controller = Controller(db, "Development", true);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
        };
        var invalidMarket = await controller.GetReadiness("invalid", Session, default);
        var missingSession = await controller.GetReadiness("india", null, default);
        var valid = await controller.GetReadiness("india", Session, default);

        Assert.Equal(400, Assert.IsType<ObjectResult>(invalidMarket.Result).StatusCode);
        Assert.Equal(400, Assert.IsType<ObjectResult>(missingSession.Result).StatusCode);
        Assert.False(Assert.IsType<SwingShadowReadinessDto>(Assert.IsType<OkObjectResult>(valid.Result).Value)
            .PrerequisitesReady);
    }

    private static SwingShadowController Controller(
        MarketEdge.Api.Data.MarketEdgeDbContext db, string environment, bool enabled)
    {
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(value => value.EnvironmentName).Returns(environment);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["SwingShadow:EnableDiagnostics"] = enabled.ToString() }).Build();
        return new SwingShadowController(new SwingShadowReadinessService(db), host.Object, config);
    }
}
