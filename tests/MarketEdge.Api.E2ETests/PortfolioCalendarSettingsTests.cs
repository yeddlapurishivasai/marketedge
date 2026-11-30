using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

internal sealed class FixtureOfficialCalendar : IOfficialExchangeCalendar
{
    internal int Reads { get; private set; }
    internal IReadOnlyList<VerifiedExchangeSession> Sessions { get; set; } = [];
    public Task<IReadOnlyList<VerifiedExchangeSession>> ReadAsync(string market, DateOnly from, DateOnly through,
        CancellationToken ct)
    {
        Reads++;
        return Task.FromResult<IReadOnlyList<VerifiedExchangeSession>>(Sessions
            .Where(s => s.Date >= from && s.Date <= through).ToArray());
    }
}

[Collection("Portfolio Telegram SQL")]
public sealed class PortfolioCalendarSettingsTests
{
    [PortfolioSqlFact]
    public async Task OwnerExtensionPreservesSessionsIsIdempotentAndDoesNotRunAnyWorkflow()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = DateTimeOffset.Parse("2044-12-01T18:00:00Z");
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var id = (await service.CreateAsync(owner, new("Calendar fixture", "india", 1000, null, "fixture"), default)).Id;
        var source = new FixtureOfficialCalendar {
            Sessions = Enumerable.Range(0, 40).Select(i => new DateOnly(2044, 11, 20).AddDays(i))
                .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                .Select(d => new VerifiedExchangeSession("india", d,
                    new(d.ToDateTime(new TimeOnly(9, 15)), TimeSpan.FromMinutes(330)),
                    new(d.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromMinutes(330)), "https://exchange.invalid/calendar")).ToArray()
        };
        var now = fixture.Clock.Now;
        var previous = source.Sessions.Last(s => s.Close < now);
        var future = source.Sessions.Where(s => s.Open > now).ToArray();
        db.Add(new PortfolioExchangeSession("india", previous.Date, previous.Open, previous.Close, "original", now.AddDays(-1)));
        db.AddRange(future.Take(9).Select(s => new PortfolioExchangeSession("india", s.Date, s.Open, s.Close, "original", now.AddDays(-1))));
        await db.SaveChangesAsync();
        var before = await service.ReadCalendarSettingsAsync(owner, id, default);
        Assert.False(before.WatchlistReady);
        Assert.Equal(9, before.FutureSessions);
        var extension = await service.ExtendCalendarAsync(owner, id, new(new(2044, 12, 29)), source, default);
        Assert.True(extension.Calendar.WatchlistReady);
        Assert.True(extension.Added > 0);
        Assert.Equal(new DateOnly(2044, 12, 29), extension.Calendar.VerifiedThrough);
        var existing = await db.Set<PortfolioExchangeSession>().AsNoTracking()
            .SingleAsync(s => s.Market == "india" && s.Date == previous.Date);
        Assert.Equal("original", existing.Source);
        Assert.Equal(now.AddDays(-1), existing.VerifiedAt);
        Assert.Equal(0, (await service.ExtendCalendarAsync(owner, id, new(new(2044, 12, 29)), source, default)).Added);
        Assert.Single(await db.Set<PortfolioActivity>().Where(a => a.PortfolioId == id && a.Kind == "calendar_extended").ToArrayAsync());
        Assert.False(await db.Set<SwingSchedule>().AnyAsync(s => s.PortfolioId == id));
        Assert.False(await db.Set<SwingScheduleJob>().AnyAsync(s => s.PortfolioId == id));
        Assert.False(await db.Set<PortfolioPlan>().AnyAsync(s => s.PortfolioId == id));
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(s => s.PortfolioId == id));
        Assert.False(await db.Set<WatchlistBudgetReservation>().AnyAsync(s => s.PortfolioId == id));
    }

    [PortfolioSqlFact]
    public async Task ConflictingOfficialHoursRollBackWithoutChangingSavedSessions()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = DateTimeOffset.Parse("2045-12-01T18:00:00Z");
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var id = (await service.CreateAsync(owner, new("Calendar conflict", "us", 1000, null, "fixture"), default)).Id;
        var open = DateTimeOffset.Parse("2045-12-04T14:30:00Z");
        db.Add(new PortfolioExchangeSession("us", new(2045, 12, 4), open, open.AddHours(6.5), "original", fixture.Clock.Now));
        await db.SaveChangesAsync();
        var source = new FixtureOfficialCalendar { Sessions = [
            new("us", new(2045, 12, 4), open, open.AddHours(3.5), "https://exchange.invalid/revised"),
            new("us", new(2045, 12, 5), open.AddDays(1), open.AddDays(1).AddHours(6.5), "https://exchange.invalid/revised")
        ] };
        var error = await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ExtendCalendarAsync(owner, id, new(new(2045, 12, 31)), source, default));
        Assert.Equal(409, error.Status);
        Assert.Equal(open.AddHours(6.5), (await db.Set<PortfolioExchangeSession>().AsNoTracking()
            .SingleAsync(s => s.Market == "us" && s.Date == new DateOnly(2045, 12, 4))).Close);
        Assert.False(await db.Set<PortfolioExchangeSession>().AnyAsync(s => s.Market == "us" && s.Date == new DateOnly(2045, 12, 5)));
        Assert.False(await db.Set<PortfolioActivity>().AnyAsync(a => a.PortfolioId == id && a.Kind == "calendar_extended"));
    }

    [PortfolioSqlFact]
    public async Task InvalidRangesAndNonOwnersNeverFetchOrImportCalendarData()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = DateTimeOffset.Parse("2046-06-01T18:00:00Z");
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var id = (await service.CreateAsync(owner, new("Calendar access", "us", 1000, null, "fixture"), default)).Id;
        var source = new FixtureOfficialCalendar();
        foreach (var through in new[] { default(DateOnly), new(2046, 5, 31), new(2047, 1, 1) })
            Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.ExtendCalendarAsync(owner, id, new(through), source, default))).Status);
        foreach (var denied in new[] { owner with { PrincipalId = Guid.NewGuid() }, owner with { TenantId = Guid.NewGuid() } })
        {
            Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.ReadCalendarSettingsAsync(denied, id, default))).Status);
            Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
                service.ExtendCalendarAsync(denied, id, new(new(2046, 6, 30)), source, default))).Status);
        }
        Assert.Equal(0, source.Reads);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ExtendPortfolioCalendar>(
            """{"through":"2046-06-30","sessions":[{"date":"2046-06-05"}]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(503, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ExtendCalendarAsync(owner, id, new(new(2046, 6, 30)), source, default))).Status);
    }
}
