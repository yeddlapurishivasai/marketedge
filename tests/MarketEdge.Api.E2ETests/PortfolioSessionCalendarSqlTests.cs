using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class PortfolioSessionCalendarSqlTests
{
    [PortfolioSqlFact]
    public async Task ScheduleCalendarReturnsOnlyVerifiedSessionsForTheBoundMarketAndDateRange()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = DateTimeOffset.Parse("2040-11-20T12:00:00Z");
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var start = new DateOnly(2040, 11, 22);
        var day = start.AddDays(1);
        await using var db = fixture.Open();
        var service = new PortfolioService(db, fixture.Clock);
        var portfolio = await service.CreateAsync(owner, new("Calendar fixture", "us", 100, null, "fixture"), default);
        await service.SetGrantAsync(owner, portfolio.Id, planner.PrincipalId, new(true, false), default);
        var open = new DateTimeOffset(day.ToDateTime(new(9, 30)), TimeSpan.FromHours(-5));
        var halfDay = new PortfolioExchangeSession("us", day, open, open.AddHours(3.5), "fixture", fixture.Clock.Now);
        db.AddRange(halfDay,
            halfDay with { Market = "india" },
            halfDay with { Date = day.AddDays(1), Open = open.AddDays(1), Close = halfDay.Close.AddDays(1), VerifiedAt = fixture.Clock.Now.AddDays(2) },
            halfDay with { Date = day.AddDays(4), Open = open.AddDays(4), Close = halfDay.Close.AddDays(4) });
        await db.SaveChangesAsync();
        var calendar = await service.ReadPlanningCalendarAsync(planner, portfolio.Id, start, day.AddDays(1), default);
        Assert.Equal(portfolio.Id, calendar.PortfolioId);
        Assert.Equal("us", calendar.Market);
        Assert.Equal(new ClawSessionDay(day, open, open.AddHours(3.5)), Assert.Single(calendar.Sessions));
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReadPlanningCalendarAsync(owner, portfolio.Id, start, day, default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReadPlanningCalendarAsync(planner, portfolio.Id, start, start.AddDays(62), default))).Status);
        await service.ArchiveAsync(owner, portfolio.Id, default);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.ReadPlanningCalendarAsync(planner, portfolio.Id, start, day, default))).Status);
    }
}
