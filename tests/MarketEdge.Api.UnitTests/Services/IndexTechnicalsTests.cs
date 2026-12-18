using FluentAssertions;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class IndexTechnicalsTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private sealed class Clock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private static IndexValuationObservation Point(string date, decimal? pe, string index = "NIFTY50",
        string? reason = null) => new()
    {
        IndexCode = index, TradeDate = DateOnly.Parse(date), Pe = pe, UnavailableReason = reason,
        SourceUrl = $"https://example.test/{index}/{date}.csv", CapturedAt = Now, Close = 25000
    };

    private static IndexPeSource Source(string index = "NIFTY50") => new()
    {
        IndexCode = index, LastAttemptAt = Now, LastSuccessAt = Now, SourceUrl = "https://example.test/official"
    };

    [Fact]
    public async Task PeriodIsCalendarBoundedSortedAndPreservesPublishedMissingValuesWithoutFillingDates()
    {
        using var db = DbContextFactory.Create();
        db.IndexPeSources.Add(Source());
        db.IndexValuationObservations.AddRange(Point("2026-12-11", 21.11m),
            Point("2026-11-12", 22), Point("2026-11-13", 23),
            Point("2026-12-10", null, reason: "Publisher unavailable"), Point("2026-12-14", 999));
        await db.SaveChangesAsync();
        var result = await new IndexTechnicalsService(db, new Clock(Now)).GetAsync("NIFTY50", "1m", default);
        result.From.Should().Be(new DateOnly(2026, 11, 13));
        result.Points.Select(x => x.Date.ToString("yyyy-MM-dd"))
            .Should().Equal("2026-11-13", "2026-12-10", "2026-12-11");
        result.Points[1].Pe.Should().BeNull();
        result.LatestPe.Should().Be(21.11m);
        result.AsOf.Should().Be(new DateOnly(2026, 12, 11));
        result.Status.Should().Be("ready");
        result.HistoryFrom.Should().Be(new DateOnly(2026, 11, 12));
    }

    [Theory]
    [InlineData("1m", "2026-11-13")]
    [InlineData("3m", "2026-09-13")]
    [InlineData("6m", "2026-06-13")]
    [InlineData("1y", "2025-12-13")]
    public async Task SupportsExactRequestedWindows(string range, string expected)
    {
        using var db = DbContextFactory.Create();
        var result = await new IndexTechnicalsService(db, new Clock(Now)).GetAsync("NIFTY50", range, default);
        result.From.Should().Be(DateOnly.Parse(expected));
        result.Range.Should().Be(range);
        result.To.Should().Be(DateOnly.FromDateTime(Now));
    }

    [Fact]
    public async Task SensexNeverBorrowsNiftyPeOrInventsAnEmptyIndexValue()
    {
        using var db = DbContextFactory.Create();
        db.IndexValuationObservations.Add(Point("2026-12-11", 21.11m));
        await db.SaveChangesAsync();
        var service = new IndexTechnicalsService(db, new Clock(Now));
        var missing = await service.GetAsync("SENSEX", "1y", default);
        missing.LatestPe.Should().BeNull();
        missing.Status.Should().Be("unavailable");
        missing.Points.Should().BeEmpty();
        db.IndexPeSources.Add(Source("SENSEX"));
        db.IndexValuationObservations.Add(Point("2026-12-11", 21.51m, "SENSEX"));
        await db.SaveChangesAsync();
        var result = await service.GetAsync("SENSEX", "1y", default);
        result.LatestPe.Should().Be(21.51m);
        result.Points.Should().HaveCount(1);
        result.SourceUrl.Should().Contain("SENSEX");
    }

    [Fact]
    public async Task SourceFailureKeepsEarlierObservationsButDoesNotClaimSuccess()
    {
        using var db = DbContextFactory.Create();
        var source = Source();
        source.LastSuccessAt = Now.AddDays(-1);
        source.LastError = "Official report request timed out.";
        db.IndexPeSources.Add(source);
        db.IndexValuationObservations.Add(Point("2026-12-11", 21.11m));
        await db.SaveChangesAsync();
        var result = await new IndexTechnicalsService(db, new Clock(Now)).GetAsync("NIFTY50", "1y", default);
        result.Status.Should().Be("refresh-failed");
        result.LatestPe.Should().Be(21.11m);
        result.Points.Should().HaveCount(1);
        result.LastCheckedAt.Should().Be(Now.AddDays(-1));
        result.LastError.Should().Contain("timed out");
        result.Warnings.Should().NotBeEmpty();
    }

    [Fact]
    public async Task LatestPublishedNaDoesNotBecomeZeroOrReuseOlderPeAsCurrent()
    {
        using var db = DbContextFactory.Create();
        db.IndexPeSources.Add(Source());
        db.IndexValuationObservations.AddRange(Point("2026-12-10", 22),
            Point("2026-12-11", null, reason: "P/E not meaningful"));
        await db.SaveChangesAsync();
        var result = await new IndexTechnicalsService(db, new Clock(Now)).GetAsync("NIFTY50", "1y", default);
        result.LatestPe.Should().BeNull();
        result.AsOf.Should().Be(new DateOnly(2026, 12, 11));
        result.Status.Should().Be("unavailable");
        result.Points[0].Pe.Should().Be(22);
        result.Points[1].Pe.Should().BeNull();
    }

    [Fact]
    public async Task StaleOrUncheckedDataRemainDatedAndFutureCapturesAreExcluded()
    {
        using var db = DbContextFactory.Create();
        db.IndexValuationObservations.Add(Point("2026-12-01", 20));
        var future = Point("2026-12-11", 999);
        future.CapturedAt = Now.AddDays(1);
        db.IndexValuationObservations.Add(future);
        await db.SaveChangesAsync();
        var service = new IndexTechnicalsService(db, new Clock(Now));
        (await service.GetAsync("NIFTY50", "1y", default)).Status.Should().Be("unverified");
        db.IndexPeSources.Add(Source());
        await db.SaveChangesAsync();
        var result = await service.GetAsync("NIFTY50", "1y", default);
        result.Status.Should().Be("stale");
        result.LatestPe.Should().Be(20);
        result.AsOf.Should().Be(new DateOnly(2026, 12, 1));
    }

    [Theory]
    [InlineData("OTHER", "1y")]
    [InlineData("NIFTY50", "10y")]
    [InlineData("SENSEX", "")]
    public async Task InvalidSelectionsAreRejected(string index, string range)
    {
        using var db = DbContextFactory.Create();
        await FluentActions.Awaiting(() => new IndexTechnicalsService(db, new Clock(Now))
            .GetAsync(index, range, default)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AllHistoryIsNotLimitedByChartLookbacks_AndReturnsOneLatestPairedVersionPerDay()
    {
        using var db = DbContextFactory.Create();
        var old = Point("2024-01-02", 18);
        old.CapturedAt = Now.AddDays(-10);
        var original = Point("2026-12-11", 21);
        original.CapturedAt = Now.AddHours(-2);
        original.Close = 25500;
        var revised = Point("2026-12-11", 22);
        revised.Close = 25600;
        db.IndexValuationObservations.AddRange(old, original, revised);
        db.IndexPeSources.Add(Source());
        await db.SaveChangesAsync();
        var result = await new IndexTechnicalsService(db, new Clock(Now)).GetAsync("NIFTY50", "all", default);
        result.From.Should().Be(new DateOnly(2024, 1, 2));
        result.Points.Should().HaveCount(2);
        result.Points.Last().Pe.Should().Be(22);
        result.Points.Last().Close.Should().Be(25600);
        result.LatestClose.Should().Be(25600);
        result.Points.Last().CapturedAt.Should().Be(Now);
        result.KnownAt.Should().Be(Now);
    }

    [Fact]
    public async Task KnownAtUsesOnlyAlreadyCapturedVersions_AndCannotLeakCurrentSourceStatusOrLaterClose()
    {
        using var db = DbContextFactory.Create();
        var legacy = Point("2026-12-11", 21);
        legacy.CapturedAt = Now.AddHours(-2);
        legacy.Close = null;
        var corrected = Point("2026-12-11", 22);
        corrected.Close = 25700;
        var backfilled = Point("2024-12-02", 19);
        db.IndexValuationObservations.AddRange(legacy, corrected, backfilled);
        var source = Source();
        source.LastError = "Later source failure not known at cutoff";
        db.IndexPeSources.Add(source);
        await db.SaveChangesAsync();
        var service = new IndexTechnicalsService(db, new Clock(Now));
        var result = await service.GetAsync("NIFTY50", "all", default, new DateTimeOffset(Now.AddHours(-1)));
        result.Points.Should().HaveCount(1, "the older trading-date backfill was captured after cutoff");
        result.LatestPe.Should().Be(21);
        result.LatestClose.Should().BeNull("a later downloaded close was not known at the original capture");
        result.CapturedAt.Should().Be(legacy.CapturedAt);
        result.LastCheckedAt.Should().BeNull();
        result.LastError.Should().BeNull();
        result.Status.Should().Be("historical");
        result.Warnings.Should().Contain(x => x.Contains("capture times"));
        var current = await service.GetAsync("NIFTY50", "all", default);
        current.LatestPe.Should().Be(22);
        current.LatestClose.Should().Be(25700);
        current.Points.Should().HaveCount(2);
    }

    [Fact]
    public async Task RevertingToPriorValueStillSelectsTheLatestRevisionByCaptureTime()
    {
        using var db = DbContextFactory.Create();
        var a = Point("2026-12-11", 21);
        a.CapturedAt = Now.AddHours(-2);
        var b = Point("2026-12-11", null, reason: "Revised unavailable");
        b.CapturedAt = Now.AddHours(-1);
        var reverted = Point("2026-12-11", 21);
        db.IndexValuationObservations.AddRange(a, b, reverted);
        await db.SaveChangesAsync();
        var service = new IndexTechnicalsService(db, new Clock(Now));
        var middle = await service.GetAsync("NIFTY50", "all", default, new DateTimeOffset(b.CapturedAt));
        middle.LatestPe.Should().BeNull();
        var current = await service.GetAsync("NIFTY50", "all", default);
        current.LatestPe.Should().Be(21);
        current.Points.Single().CapturedAt.Should().Be(Now);
    }

    [Theory]
    [InlineData("1970-01-01T00:00:00Z")]
    [InlineData("2026-12-14T00:00:00Z")]
    public async Task RejectsInvalidKnownAtCutoff(string value)
    {
        using var db = DbContextFactory.Create();
        await FluentActions.Awaiting(() => new IndexTechnicalsService(db, new Clock(Now))
            .GetAsync("NIFTY50", "all", default, DateTimeOffset.Parse(value)))
            .Should().ThrowAsync<ArgumentException>();
    }
}
