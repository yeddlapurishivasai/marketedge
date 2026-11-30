using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class SwingScheduleSqlTests
{
    [PortfolioSqlFact]
    public async Task DisabledByDefault_SeparateGrants_ClaimOnceAndFenceOnStop()
    {
        var fixture = new SwingPortfolioPaperFlowFixture();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        var open = new DateTimeOffset(2031, 11, 28, 14, 30, 0, TimeSpan.Zero);
        var close = open.AddHours(3.5);
        var day = DateOnly.FromDateTime(open.Date);
        fixture.Clock.Now = open.AddHours(-2);
        async Task<T> Api<T>(Func<PortfolioService,Task<T>> invoke)
        {
            await using var db = fixture.Open();
            return await invoke(new(db, fixture.Clock));
        }
        var portfolio = await Api(s => s.CreateAsync(owner,new("Short US day","us",1000,"fixture","model"),default));
        var id = portfolio.Id;
        await using (var db = fixture.Open())
        {
            db.AddRange(new PortfolioGrant(id, planner.PrincipalId, true, false), new PortfolioGrant(id,executor.PrincipalId,false,true),
                new PortfolioExchangeSession("us",day,open,close,"smoke",open.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        Task<SwingScheduleView> Status(PortfolioActor who, string? lane = null) =>
            Api(s => s.GetSwingScheduleAsync(who,id,lane,default));
        Task<SwingScheduleView> Set(PortfolioActor who, bool enabled,int version) =>
            Api(s => s.SetSwingScheduleAsync(who,id,new(enabled,60,version),default));
        Task<SwingClaimResponse> Claim(PortfolioActor who, string lane) =>
            Api(s => s.ClaimSwingJobAsync(who,id,lane,new("us"),default));
        Task Finish(PortfolioActor who, string lane, Guid job) =>
            Api(async s => {await s.FinishSwingJobAsync(who,id,lane,new(job,"succeeded",null),default);return true;});
        Assert.False((await Status(owner)).Enabled);
        Assert.Null((await Claim(executor,"execute")).Job);
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(() => Set(executor,true,0))).Status);
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(() => Status(planner,"execute"))).Status);
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(() => Status(executor with {TenantId=Guid.NewGuid()},"execute"))).Status);
        var enabled = await Set(owner,true,0);
        Assert.Equal(1,enabled.Version);
        Assert.Equal(open.AddMinutes(30), enabled.Next!.DueAt);
        Assert.Equal(close.AddMinutes(60),(await Status(planner,"plan")).Next!.DueAt);
        Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => Set(owner,false,0))).Status);
        fixture.Clock.Now = open.AddMinutes(30);
        Assert.Null((await Claim(planner,"plan")).Job);
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(() => Claim(planner,"execute"))).Status);
        var results = await Task.WhenAll(Claim(executor,"execute"),Claim(executor,"execute"));
        var morning = Assert.Single(results.Select(r => r.Job).Where(j => j != null))!;
        Assert.Equal("morning",morning.Window.Slot);
        Assert.Null((await Claim(executor,"execute")).Job);
        Assert.Equal("running",(await Status(owner)).Status);
        var guarded = executor with {ScheduleJobId=morning.JobId};
        await Api(s => s.AgentStateAsync(guarded,id,default));
        await Finish(executor,"execute",morning.JobId);
        await Finish(executor,"execute",morning.JobId);
        Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => Api(s => s.AgentStateAsync(guarded,id,default)))).Status);
        Assert.Null((await Status(planner,"plan")).Last);
        Assert.Equal(close.AddMinutes(-30),(await Status(owner)).Next!.DueAt);
        fixture.Clock.Now = close.AddMinutes(-29);
        var afternoon = (await Claim(executor,"execute")).Job!;
        Assert.Equal("afternoon",afternoon.Window.Slot);
        var stopped = await Set(owner,false,1);
        Assert.False(stopped.Enabled);
        Assert.Equal("worker_interrupted_or_unconfirmed",stopped.Last!.ErrorCode);
        Assert.Collection(stopped.Recent!,
            j => { Assert.Equal("afternoon", j.Slot); Assert.Equal("failed", j.Status); },
            j => { Assert.Equal("morning", j.Slot); Assert.Equal("succeeded", j.Status); });
        Assert.Null((await Status(executor,"execute")).Recent);
        var late = new PortfolioTickRequest(Guid.NewGuid(),portfolio.Revision,"afternoon",[],null,afternoon.Window.DueAt);
        await using (var db = fixture.Open())
        {
            var service = new PortfolioService(db,fixture.Clock);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => service.ExecuteTickAsync(
                executor with {ScheduleJobId=afternoon.JobId},id,late,false,new(db),default))).Status);
            Assert.False(await db.Set<PortfolioTick>().AnyAsync(t => t.PortfolioId == id));
        }
        await Set(owner,true,2);
        Assert.Null((await Claim(executor,"execute")).Job);
        fixture.Clock.Now = close.AddMinutes(65); // host missed post-close; don't dispatch overnight
        Assert.Null((await Claim(planner,"plan")).Job);
        Assert.Equal("no_worker_claim",(await Status(planner,"plan")).Last!.ErrorCode);
        Assert.Equal(2, (await Status(owner)).Recent!.Count);
        fixture.Clock.Now = close.AddDays(1);
        Assert.Null((await Claim(planner,"plan")).Job);
        Assert.Null((await Claim(executor,"execute")).Job);
        await using var counts = fixture.Open();
        Assert.Equal(2,await counts.Set<SwingScheduleJob>().CountAsync(j => j.PortfolioId == id));
        for (var daysAgo = 1; daysAgo <= 21; daysAgo++)
        {
            var old = open.AddDays(-daysAgo);
            counts.Add(new SwingScheduleJob { Id = Guid.NewGuid(), PrincipalId = executor.PrincipalId, PortfolioId = id,
                Session = day.AddDays(-daysAgo), Slot = "morning", Version = 1, DueAt = old, ExpiresAt = old.AddMinutes(5),
                StartedAt = old, FinishedAt = old.AddSeconds(1), Status = "succeeded" });
        }
        await counts.SaveChangesAsync();
        var recent = (await Status(owner)).Recent!;
        Assert.Equal(20, recent.Count);
        Assert.Equal(day.AddDays(-18), recent[^1].Session);
        Assert.Equal(recent.OrderByDescending(j => j.DueAt), recent.AsEnumerable());
    }

    [PortfolioSqlFact]
    public async Task VerifiedIndiaPostCloseIsOneJobEvenAfterRestartAndDelayChange()
    {
        var fixture = new SwingPortfolioPaperFlowFixture();
        var owner = new PortfolioActor(Guid.NewGuid(),Guid.NewGuid());
        var planner = owner with {PrincipalId=Guid.NewGuid()};
        var open = new DateTimeOffset(2032,2,4,3,45,0,TimeSpan.Zero);
        var close = open.AddMinutes(375);
        var day = DateOnly.FromDateTime(open.Date);
        fixture.Clock.Now = open;
        await using var db = fixture.Open();
        var service = new PortfolioService(db,fixture.Clock);
        var id = (await service.CreateAsync(owner,new("India normal","india",1000,"fixture","model"),default)).Id;
        db.AddRange(new PortfolioGrant(id,planner.PrincipalId,true,false),
            new PortfolioExchangeSession("india",day,open,close,"smoke",open.AddMinutes(15)));
        await db.SaveChangesAsync();
        Assert.Null((await service.SetSwingScheduleAsync(owner,id,new(true,45,0),default)).Next);
        fixture.Clock.Now = open.AddMinutes(15);
        Assert.Equal(open.AddMinutes(30),(await service.GetSwingScheduleAsync(owner,id,null,default)).Next!.DueAt);
        fixture.Clock.Now = close.AddMinutes(46);
        async Task<SwingClaimResponse> Poll()
        {
            await using var fresh = fixture.Open();
            return await new PortfolioService(fresh,fixture.Clock).ClaimSwingJobAsync(planner,id,"plan",new("india"),default);
        }
        var claim = (await Poll()).Job!;
        Assert.Equal(day,claim.Window.Session);
        Assert.Equal(close.AddMinutes(45),claim.Window.DueAt);
        Assert.Null((await Poll()).Job);
        await service.FinishSwingJobAsync(planner,id,"plan",new(claim.JobId,"failed","budget_blocked"),default);
        Assert.Equal("budget_blocked",(await service.GetSwingScheduleAsync(owner,id,null,default)).Last!.ErrorCode);
        await service.SetSwingScheduleAsync(owner,id,new(true,60,1),default);
        fixture.Clock.Now = close.AddHours(1);
        Assert.Null((await Poll()).Job); // window changed, natural key didn't
    }
}
