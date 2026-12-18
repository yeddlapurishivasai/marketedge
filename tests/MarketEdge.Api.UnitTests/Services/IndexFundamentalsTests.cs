using FluentAssertions;
using System.Text.Json;
using Azure.Storage.Queues;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class IndexFundamentalsTests
{
    private static readonly DateOnly Quarter = new(2026, 9, 30);
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private sealed class Clock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private static void Members(MarketEdgeDbContext db, string index = "NIFTY50")
    {
        db.IndexMemberships.AddRange(Enumerable.Range(1, index == "NIFTY50" ? 50 : 30).Select(id =>
            new IndexMembership
            {
                IndexCode = index, SnapshotDate = DateOnly.FromDateTime(Now), Isin = $"INE{id:D9}",
                StockId = id, Symbol = $"TEST{id}", CompanyName = $"Company {id:D2}",
                SourceUrl = "https://example.test/verified-members", CapturedAt = Now
            }));
        db.IndexMembershipSources.Add(new() { IndexCode = index, LastAttemptAt = Now, LastSuccessAt = Now });
    }

    private static StockQuarterlyFundamentals Result(int stock, DateOnly quarter, decimal? revenue = 100,
        decimal? profit = 10, decimal? eps = 2, string basis = "consolidated", string source = "screener") =>
        new()
        {
            StockId = stock, QuarterEnd = quarter, ReportingBasis = basis, Revenue = revenue,
            OperatingProfit = profit, NetProfit = profit, Eps = eps, Source = source,
            SourceUrl = "https://example.test/reported", CapturedAt = Now, UpdatedAt = Now
        };

    [Fact]
    public async Task AnalysisQuarterIgnoresLaterCapturesAndFutureReportDates()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        var later = Result(1, Quarter, profit: 500);
        later.CapturedAt = Now.AddMinutes(1);
        var notYetReported = Result(2, Quarter);
        notYetReported.ReportedAt = DateOnly.FromDateTime(Now.AddDays(1));
        var prior = new DateOnly(2026, 6, 30);
        db.StockQuarterlyFundamentals.AddRange(later, notYetReported,
            Result(1, prior, profit: 12), Result(1, prior.AddYears(-1), profit: 10));
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now.AddHours(1)))
            .GetAsync("NIFTY50", null, default, new DateTimeOffset(Now));
        result.QuarterEnd.Should().Be(prior);
        result.Summary.Pat.Value.Should().Be(20);
        var evidence = IndexRangeEngine.Evidence(result, null, DateOnly.FromDateTime(Now));
        evidence.Coverage.Should().BeApproximately(5m / 300m, .000001m);
        evidence.FundamentalSignal.Should().BePositive();
    }

    [Fact]
    public async Task AggregatesMatchedTotals_NotMeanGrowth_AndUsesEveryMemberInDenominators()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.StockQuarterlyFundamentals.AddRange(
            Result(1, Quarter, 200, 20, 20), Result(1, Quarter.AddYears(-1), 100, 10, 10),
            Result(2, Quarter, 990, 11, 11), Result(2, Quarter.AddYears(-1), 900, 10, 10),
            Result(3, Quarter, 8000, null, null));
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", null, default);
        result.Companies.Should().HaveCount(50);
        result.Summary.Total.Should().Be(50);
        result.Summary.Reported.Should().Be(3);
        result.Summary.ReportedPct.Should().Be(6);
        result.Summary.GrowingPct.Should().Be(4);
        result.Summary.GrowthUnknown.Should().Be(48);
        result.Summary.Sales.Should().Be(new FundamentalGrowth(19, 2, 0, 1190, 1000));
        result.Summary.Pat.Value.Should().Be(55);
        result.Summary.Pat.CurrentValue.Should().Be(31);
        result.Summary.Pat.PreviousValue.Should().Be(20);
        result.Summary.Eps.Should().Be(new FundamentalGrowth(55, 2, 0));
        result.Companies.Count(x => x.Status == "not-reported").Should().Be(47);
        result.QuarterEnd.Should().Be(Quarter);
    }

    [Fact]
    public async Task ComparisonsRequireSameQuarterBasisAndProvider_AndNeverUseLatestSnapshotInstead()
    {
        using var db = DbContextFactory.Create();
        Members(db, "SENSEX");
        db.StockQuarterlyFundamentals.AddRange(
            Result(1, Quarter), Result(1, Quarter.AddYears(-1), basis: "standalone"),
            Result(2, Quarter), Result(2, Quarter.AddYears(-1), source: "other"),
            Result(3, Quarter.AddMonths(-3)), Result(3, Quarter.AddMonths(-15)),
            Result(4, Quarter.AddYears(-1)));
        db.IndianEarningsFundamentals.Add(new() { Ticker = "TEST4", LatestQuarterEnd = Quarter, Revenue = 1 });
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("SENSEX", Quarter, default);
        result.Summary.Reported.Should().Be(2);
        result.Summary.Sales.Value.Should().BeNull();
        result.Summary.Growing.Should().Be(0);
        result.Summary.GrowthUnknown.Should().Be(30);
        result.Companies.Single(x => x.Symbol == "TEST4").Status.Should().Be("not-reported");
    }

    [Fact]
    public async Task ZeroAndLossBasesRemainExplicit_AndMissingDataIsNotGrowthOrZero()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.StockQuarterlyFundamentals.AddRange(
            Result(1, Quarter, 100, 10, 2), Result(1, Quarter.AddYears(-1), 0, 0, 0),
            Result(2, Quarter, null, -5, -1), Result(2, Quarter.AddYears(-1), 100, -10, -2));
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", Quarter, default);
        var first = result.Companies[0];
        first.Sales.Value.Should().BeNull();
        first.Eps.Value.Should().BeNull();
        first.Growing.Should().BeTrue();
        result.Companies[1].Pat.Should().Be(new FundamentalGrowth(50, 1, 1, -5, -10));
        result.Companies[1].Growing.Should().BeFalse("shrinking losses are not positive PAT");
        result.Summary.Sales.Value.Should().BeNull("only the zero-baseline first company is matched");
        result.Summary.Sales.Comparable.Should().Be(1);
        result.Summary.GrowingPct.Should().Be(2);
        result.Summary.Eps.Value.Should().Be(50);
    }

    [Fact]
    public async Task UsesCurrentMembershipForPastQuarter_AndKeepsUnmappedCompaniesVisible()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.IndexMemberships.Add(new()
        {
            IndexCode = "NIFTY50", SnapshotDate = new(2026, 6, 30), Isin = "OLDMEMBER",
            StockId = 99, CompanyName = "Former member", SourceUrl = "https://example.test/old", CapturedAt = Now
        });
        var unmapped = db.IndexMemberships.Local.Single(x => x.StockId == 50);
        unmapped.StockId = null;
        var quarter = Quarter.AddMonths(-3);
        db.StockQuarterlyFundamentals.Add(Result(1, quarter));
        db.StockQuarterlyFundamentals.Add(Result(99, quarter));
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", quarter, default);
        result.Companies.Should().HaveCount(50).And.NotContain(x => x.CompanyName == "Former member");
        result.Companies.Single(x => x.CompanyName == "Company 50").Status.Should().Be("unmapped");
        result.Summary.Reported.Should().Be(1);
        result.MembershipAsOf.Should().Be(DateOnly.FromDateTime(Now));
        result.Quarters.Should().Contain(Quarter);
    }

    [Fact]
    public async Task SourceFailureRetainsDatedMembership_AndDoesNotInventFilingDatesOrMarketCaps()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.IndexMembershipSources.Local.Single().LastError = "Source returned an incomplete response.";
        var row = Result(1, Quarter);
        row.ReportedAt = Quarter.AddDays(-1);
        db.StockQuarterlyFundamentals.Add(row);
        db.IndianStockFundamentals.Add(new() { StockId = 1, MarketCap = 123456789, UpdatedAt = Now });
        db.IndianStockFundamentals.Add(new() { StockId = 2, MarketCap = 999, UpdatedAt = Now.AddDays(1) });
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", null, default);
        result.MembershipStatus.Should().Be("refresh-failed");
        result.MembershipError.Should().Contain("incomplete");
        result.Companies.Should().HaveCount(50);
        result.Companies[0].ReportedAt.Should().BeNull();
        result.Companies[0].MarketCap.Should().Be(123456789);
        result.Companies[0].MarketCapAsOf.Should().Be(Now);
        result.Companies[1].MarketCap.Should().BeNull();
    }

    [Fact]
    public async Task MissingMembershipIsUnavailable_NotAnEmptySuccessfulIndex()
    {
        using var db = DbContextFactory.Create();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("SENSEX", null, default);
        result.MembershipStatus.Should().Be("unavailable");
        result.Summary.ReportedPct.Should().BeNull();
        result.Summary.GrowingPct.Should().BeNull();
        result.Warnings.Should().NotBeEmpty();
    }

    [Fact]
    public async Task MarketCapUsesNightlyTechnicalSource_AndRejectsFutureObservations()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.IndianStockFundamentals.Add(new() { StockId = 1, MarketCap = 10, UpdatedAt = Now.AddDays(-2) });
        db.IndianTickerTechnical.AddRange(
            new() { Ticker = "TEST1", AsOfDate = DateOnly.FromDateTime(Now.AddDays(-1)), MarketCap = 100, UpdatedAt = Now.AddDays(-1) },
            new() { Ticker = "TEST1", AsOfDate = DateOnly.FromDateTime(Now), MarketCap = 200, UpdatedAt = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified) },
            new() { Ticker = "TEST1", AsOfDate = DateOnly.FromDateTime(Now.AddDays(1)), MarketCap = 9999, UpdatedAt = Now.AddDays(1) });
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", Quarter, default);
        result.Companies[0].MarketCap.Should().Be(200);
        result.Companies[0].MarketCapAsOf.Should().Be(Now);
        result.Companies[0].MarketCapAsOf!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task ReportedPatRetainsLargeLossesAndExposesAmounts_NotAnExpectedPositiveTarget()
    {
        using var db = DbContextFactory.Create();
        Members(db);
        db.StockQuarterlyFundamentals.AddRange(
            Result(1, Quarter, profit: -5451), Result(1, Quarter.AddYears(-1), profit: 76248),
            Result(2, Quarter, profit: 10000), Result(2, Quarter.AddYears(-1), profit: 5000));
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", Quarter, default);
        result.Summary.Pat.CurrentValue.Should().Be(4549);
        result.Summary.Pat.PreviousValue.Should().Be(81248);
        result.Summary.Pat.Value.Should().BeNegative();
        result.Companies[0].Pat.CurrentValue.Should().Be(-5451);
    }

    [Fact]
    public async Task RefreshStatusDistinguishesFailedCheckFromLastSuccessfulIndexRefresh()
    {
        using var db = DbContextFactory.Create();
        db.FundamentalsSchedules.Add(new() { Market = "india", Enabled = true, HourLocal = 20 });
        var marker = """{"indexFundamentalsRefresh":"fresh-v1"}""";
        db.JobRuns.AddRange(
            new() { Id = 1, Market = "india", JobType = "fundamentals", Status = "completed", Parameters = marker, CompletedAt = DateTime.SpecifyKind(Now.AddDays(-1), DateTimeKind.Unspecified) },
            new() { Id = 2, Market = "india", JobType = "fundamentals", Status = "failed", Parameters = marker, CompletedAt = Now },
            new() { Id = 3, Market = "india", JobType = "fundamentals", Status = "completed", Parameters = """{"symbols":["OTHER"]}""", CompletedAt = Now });
        await db.SaveChangesAsync();
        var result = await new IndexFundamentalsService(db, new Clock(Now)).GetAsync("NIFTY50", null, default);
        result.Refresh!.Enabled.Should().BeTrue();
        result.Refresh.HourIst.Should().Be(20);
        result.Refresh.Status.Should().Be("failed");
        result.Refresh.LastSuccessfulAt.Should().Be(Now.AddDays(-1));
        result.Refresh.LastSuccessfulAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("india", "stage2", "fresh-v1")]
    [InlineData("india", "all", null)]
    [InlineData("us", "stage2", null)]
    public async Task OnlyVerifiedIndexRefreshScopeReceivesFreshnessMarker(string market, string universe, string? marker)
    {
        using var db = DbContextFactory.Create();
        var service = new IngestionService(db, new Mock<QueueClient>().Object, NullLogger<IngestionService>.Instance);
        var id = await service.TriggerFundamentalsAsync(market, "nightly", universe: universe);
        var job = await db.JobRuns.FindAsync(id);
        using var parameters = JsonDocument.Parse(job!.Parameters!);
        parameters.RootElement.GetProperty("indexFundamentalsRefresh").GetString().Should().Be(marker);
    }

    [Theory]
    [InlineData("OTHER", "2026-09-30")]
    [InlineData("NIFTY50", "2026-08-31")]
    [InlineData("NIFTY50", "2026-12-31")]
    [InlineData("NIFTY50", "0001-03-31")]
    public async Task RejectsInvalidIndexOrIncompleteQuarter(string index, string quarter)
    {
        using var db = DbContextFactory.Create();
        await FluentActions.Awaiting(() => new IndexFundamentalsService(db, new Clock(Now))
            .GetAsync(index, DateOnly.Parse(quarter), default)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task DefaultQuarterUsesIstCalendar_NotUtcDate()
    {
        using var db = DbContextFactory.Create();
        var service = new IndexFundamentalsService(db, new Clock(new(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc)));
        var result = await service.GetAsync("NIFTY50", null, default);
        result.QuarterEnd.Should().Be(new DateOnly(2026, 12, 31));
    }
}
