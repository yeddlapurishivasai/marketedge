using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace MarketEdge.Api.E2ETests;

public sealed class AzureSwingBindingTests
{
    [Theory]
    [InlineData("india", "2026-11-30", "2026-11-30T16:30:00Z")]
    [InlineData("us", "2026-11-30", "2026-11-30T23:30:00Z")]
    [InlineData("us", "2026-07-02", "2026-07-02T23:30:00Z")]
    [InlineData("us", "2026-11-27", "2026-11-27T23:30:00Z")]
    public void NightlyClockIsFixedInIndiaEvenAcrossDstOrAShortUsSession(string market, string day, string utc) =>
        Assert.Equal(DateTimeOffset.Parse(utc), PortfolioService.FixedWatchlistTime(market, DateOnly.Parse(day)));

    [PortfolioSqlFact]
    public async Task EmbeddedSchedulerPreviewsBothLanesAndClaimsEachVerifiedWindowOnlyOnce()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var chat = owner with { PrincipalId = Guid.NewGuid() };
        var unrelated = owner with { PrincipalId = Guid.NewGuid() };
        var day = new DateOnly(2037,11,27);
        var open = new DateTimeOffset(2037,11,27,14,30,0,TimeSpan.Zero);
        var close = open.AddHours(3.5);
        fixture.Clock.Now = open.AddHours(-2);
        await using var db = fixture.Open();
        var id = (await new PortfolioService(db,fixture.Clock).CreateAsync(owner,new("Short US day","us",1000m,null,"fixture"),default)).Id;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["Portfolios:AzureSwing:TenantId"]=owner.TenantId.ToString(),["Portfolios:AzureSwing:OwnerId"]=owner.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:us"]=id.ToString(),["Portfolios:AzureSwing:ChatPlanner"]=chat.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:Planner"]=Guid.NewGuid().ToString(),["Portfolios:AzureSwing:Executor"]=Guid.NewGuid().ToString()
        }).Build();
        db.Add(new PortfolioExchangeSession("us",day,open,close,"fixture",fixture.Clock.Now));
        await db.SaveChangesAsync();
        var s = new PortfolioService(db,fixture.Clock,cfg);
        await s.SetSwingScheduleAsync(owner,id,new(true,60,0),default);
        var preview = JsonSerializer.SerializeToElement(await s.EmbeddedScheduleAsync(chat,id,default),new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var windows = preview.GetProperty("next").EnumerateArray().ToDictionary(v=>v.GetProperty("slot").GetString()!,
            v=>v.GetProperty("dueAt").GetDateTimeOffset());
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(open.AddMinutes(30),windows["morning"]);
        Assert.Equal(close.AddMinutes(-30),windows["afternoon"]);
        Assert.Equal(PortfolioService.FixedWatchlistTime("us",day),windows["watchlist"]);
        Assert.False(await db.Set<SwingScheduleJob>().AnyAsync(j=>j.PortfolioId==id));
        async Task<SwingClaim?> Claim(string lane) => (await s.ClaimSwingJobAsync(chat,id,lane,new("us"),default,embedded:true)).Job;
        Assert.Null(await Claim("plan")); Assert.Null(await Claim("execute"));
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(()=>s.EmbeddedScheduleAsync(unrelated,id,default))).Status);
        Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(()=>s.ClaimSwingJobAsync(unrelated,id,"execute",new("us"),default,embedded:true))).Status);
        foreach (var slot in new[] {"morning","afternoon","watchlist"})
        {
            fixture.Clock.Now=windows[slot].AddSeconds(1);
            var lane=slot=="watchlist"?"plan":"execute";
            var job=Assert.IsType<SwingClaim>(await Claim(lane));
            Assert.Equal(slot,job.Window.Slot); Assert.Equal(day,job.Window.Session); Assert.Null(await Claim(lane));
            if(slot=="watchlist"){
                var guarded=chat with {ScheduleJobId=job.JobId};
                Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>s.RunManualPaperAsync(guarded,id,null!,null!,null!,null!,new(db),default))).Status);
            }
            await s.FinishSwingJobAsync(chat,id,lane,new(job.JobId,"succeeded",null),default,embedded:true);
        }
        Assert.Equal(3,await db.Set<SwingScheduleJob>().CountAsync(j=>j.PortfolioId==id));
        Assert.False(await db.Set<PortfolioTick>().AnyAsync(t=>t.PortfolioId==id));
    }

    [PortfolioSqlFact]
    public async Task ConfiguredWorkloadsUseTheirOwnLaneWithoutProvisioningSqlGrants()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = new DateTimeOffset(2000, 1, 3, 0, 0, 0, TimeSpan.Zero);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var chat = owner with { PrincipalId = Guid.NewGuid() };
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        var stranger = owner with { PrincipalId = Guid.NewGuid() };
        await using var db = fixture.Open();
        var setup = new PortfolioService(db, fixture.Clock);
        async Task<Guid> Create(string market) => (await setup.CreateAsync(owner,
            new("Fixture Swing", market, 1000m, null, "fixture"), default)).Id;
        var india = await Create("india"); var us = await Create("us"); var other = await Create("us");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Portfolios:AzureSwing:TenantId"]=owner.TenantId.ToString(),
            ["Portfolios:AzureSwing:OwnerId"]=owner.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:india"]=india.ToString(), ["Portfolios:AzureSwing:us"]=us.ToString(),
            ["Portfolios:AzureSwing:ChatPlanner"]=chat.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:Planner"]=planner.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:Executor"]=executor.PrincipalId.ToString()
        }).Build();
        var service = new PortfolioService(db, fixture.Clock, config);
        async Task Missing(Func<Task> action) => Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);
        foreach (var id in new[] { india, us })
        {
            var status = await service.GetSwingScheduleAsync(planner, id, "plan", default);
            Assert.False(status.Enabled);
            Assert.False((await service.GetSwingScheduleAsync(executor, id, "execute", default)).Enabled);
            await Missing(() => service.GetSwingScheduleAsync(chat, id, "plan", default));
            await Missing(() => service.GetSwingScheduleAsync(planner, id, "execute", default));
            await Missing(() => service.GetSwingScheduleAsync(executor, id, "plan", default));
            await Missing(() => service.SetSwingScheduleAsync(planner, id, new(true, 60, 0), default));
        }
        await Missing(() => service.GetSwingScheduleAsync(planner, other, "plan", default));
        await Missing(() => service.GetSwingScheduleAsync(planner with { TenantId = Guid.NewGuid() }, us, "plan", default));
        await Missing(() => service.GetSwingScheduleAsync(stranger, india, "plan", default));
        var book = await db.Set<PaperPortfolio>().SingleAsync(p => p.Id == india);
        var binding = Assert.IsType<AzureSwingBinding>(AzureSwingBinding.For(config, book));
        Assert.True(binding.Allows(chat, "plan", true));
        Assert.False(binding.Allows(chat with { ScheduleJobId=Guid.NewGuid() }, "plan", true));
        Assert.False(binding.Allows(chat, "execute", true));
        Assert.False(binding.Allows(executor, "openPositions", true));
        Assert.Null(AzureSwingBinding.For(config, new PaperPortfolio {
            Id = india, TenantId = owner.TenantId, OwnerId = stranger.PrincipalId, Name="foreign", Market="india", Currency="INR"
        }));
        await Missing(() => service.PlanningScreenAsync(stranger, india, new(db), default));
        await Missing(() => service.PlanningScreenAsync(chat, other, new(db), default));
        await Missing(() => service.PlanningScreenAsync(chat, india, new(db), default, new DateOnly(2024, 1, 4)));
        // An empty fixture calendar is a data precondition, not an access denial.
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() =>
            service.PlanningScreenAsync(chat, india, new(db), default))).Status);
        var enabled = await service.SetSwingScheduleAsync(owner, us, new(true, 60, 0), default);
        Assert.DoesNotContain("missing_dedicated_planner_grant", enabled.Blockers);
        Assert.DoesNotContain("missing_dedicated_executor_grant", enabled.Blockers);
        Assert.False(await db.Set<PortfolioGrant>().AnyAsync(g => g.PortfolioId == us || g.PortfolioId == india));
    }
}
