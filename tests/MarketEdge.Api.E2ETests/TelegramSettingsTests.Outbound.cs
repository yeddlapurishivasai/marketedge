using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramSettingsTests
{
    [PortfolioSqlFact]
    public async Task OwnerInboxPreservesTopicsAndConsumesEachScopedCommandBeforeAnswering()
    {
        await using var s=await Scenario.CreateAsync();
        await s.Put(s.India,await s.Settings(s.India),token:s.Token);
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["Portfolios:AzureSwing:TenantId"]=s.Users.Owner.Tid.ToString(),["Portfolios:AzureSwing:OwnerId"]=s.Users.Owner.Oid.ToString(),
            ["Portfolios:AzureSwing:india"]=s.India.ToString(),["Portfolios:AzureSwing:us"]=s.Us.ToString(),
            ["Portfolios:AzureSwing:ChatPlanner"]=s.Users.Planner.Oid.ToString(),["Portfolios:AzureSwing:Planner"]=Guid.NewGuid().ToString(),
            ["Portfolios:AzureSwing:Executor"]=s.Users.Executor.Oid.ToString()}).Build();
        var group=long.Parse(s.Chat); var owner=new PortfolioActor(s.Users.Owner.Tid,s.Users.Owner.Oid);
        var app=owner with {PrincipalId=s.Users.Planner.Oid};
        foreach(var (id,thread) in new[]{(s.India,7),(s.Us,8)}){
            var settings=await s.Settings(id); var dest=new TelegramOutboundTopic(s.Chat,thread,Bot(settings),Route(settings));
            await using var db=s.Fixture.Open(); var svc=new TelegramSettingsService(db,s.Fixture.Clock,s.Cipher);
            var proof=await svc.TestOutboundAsync(owner,id,dest,new FixtureTopicSender(),default);
            await svc.ConfirmOutboundAsync(owner,id,new(dest,proof.Receipt),default);
        }
        var date=s.Fixture.Clock.Now.ToUnixTimeSeconds(); var listener=new ClawInboxRequest(Guid.NewGuid());
        var seq=1; var offset=0L;
        async Task<JsonElement> Receive(object message,bool expectRead=true) {
            await using var db=s.Fixture.Open(); var svc=new TelegramSettingsService(db,s.Fixture.Clock,s.Cipher);
            Task<JsonElement> Read(string token,string method,object args,CancellationToken ct) {
                Assert.True(expectRead); Assert.Equal(s.Token,token);
                if(method=="getMe")return Task.FromResult(JsonSerializer.SerializeToElement(new{id=long.Parse(s.BotId),username="FixtureBot"}));
                Assert.Equal(offset,JsonSerializer.SerializeToElement(args).GetProperty("offset").GetInt64());
                return Task.FromResult(JsonSerializer.SerializeToElement(new[]{new{update_id=seq,message}}));
            }
            var answer=await svc.ReadClawInboxAsync(app,s.India,listener,cfg,Read,default);
            if(expectRead) offset=++seq;
            return JsonSerializer.SerializeToElement(answer,new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        object Message(long sender,int thread,string text) => new {from=new{id=sender,is_bot=false},date,text,
            chat=new{id=group,type="supergroup",is_forum=true},is_topic_message=true,message_thread_id=thread};
        Assert.Equal("awaiting_owner_link",(await Receive(new{},false)).GetProperty("status").GetString());
        var code=Code(await s.Challenge(s.India,"owner",await s.Settings(s.India)));
        await Receive(new {from=new{id=1234,is_bot=false},chat=new{id=1234,type="private"},date,text="/link "+code});
        Assert.True((await s.Settings(s.Us)).GetProperty("enabled").GetBoolean());
        foreach(var ignored in new[]{Message(4321,8,"/paper"),Message(1234,1,"/paper"),Message(1234,8,"/paper@WrongBot")})
            Assert.Equal(JsonValueKind.Null,(await Receive(ignored)).GetProperty("command").ValueKind);
        foreach(var verb in new[]{"ask","watchlist","paper","schedule"}){
            var accepted=(await Receive(Message(1234,8,"/"+verb+"@FixtureBot"+(verb=="ask"?" what is waiting?":"")))).GetProperty("command");
            Assert.Equal(verb,accepted.GetProperty("action").GetString());
            Assert.Equal(s.Us,accepted.GetProperty("portfolioId").GetGuid());
            var reply=new ClawInboxReply(accepted.GetProperty("receipt").GetGuid(),"Fixture receipt");
            var fake=new FixtureTopicSender();
            async Task Respond(Guid id) {
                await using var db=s.Fixture.Open(); var svc=new TelegramSettingsService(db,s.Fixture.Clock,s.Cipher);
                await svc.ReplyToClawInboxAsync(app,id,reply,cfg,fake,default);
            }
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>Respond(s.India))).Status);
            await Respond(s.Us);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>Respond(s.Us))).Status);
            Assert.Equal((group,8,"Fixture receipt"),Assert.Single(fake.Posts));
        }
        var plain=(await Receive(Message(1234,8,"what is waiting?"))).GetProperty("command");
        Assert.Equal(("ask","what is waiting?",s.Us),(plain.GetProperty("action").GetString(),plain.GetProperty("question").GetString(),plain.GetProperty("portfolioId").GetGuid()));
        object Direct(long sender,string text) => new {from=new{id=sender,is_bot=false},chat=new{id=sender,type="private"},date,text};
        foreach(var ignored in new[]{Direct(4321,"how are my portfolios?"),Direct(1234,"/paper")})
            Assert.Equal(JsonValueKind.Null,(await Receive(ignored)).GetProperty("command").ValueKind);
        var direct=(await Receive(Direct(1234,"how are my portfolios?"))).GetProperty("command");
        Assert.Equal(TelegramSettingsService.DirectAsk,direct.GetProperty("action").GetString());
        Assert.Equal(s.India,direct.GetProperty("portfolioId").GetGuid());
        var dm=new FixtureTopicSender(); var answer=new ClawInboxReply(direct.GetProperty("receipt").GetGuid(),"Fixture answer");
        async Task Answer(Guid id) {
            await using var db=s.Fixture.Open(); var svc=new TelegramSettingsService(db,s.Fixture.Clock,s.Cipher);
            await svc.ReplyToClawInboxAsync(app,id,answer,cfg,dm,default);
        }
        Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>Answer(s.Us))).Status);
        await Answer(s.India);
        Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>Answer(s.India))).Status);
        Assert.Equal((1234L,0,"Fixture answer"),Assert.Single(dm.Posts));
    }
    private sealed class FixtureTopicSender : ITelegramTopicTestSender
    {
        public List<(long Chat, int Thread, string Text)> Posts { get; } = [];
        public bool FailAfterSend { get; set; }
        public Task SendWatchlistAsync(string botToken, long chat, int thread, string text, CancellationToken ct)
        {
            Assert.EndsWith(new string('A', 40), botToken);
            Posts.Add((chat, thread, text));
            if (FailAfterSend) throw new PortfolioError(502, "Fixture: response lost.");
            return Task.CompletedTask;
        }
        public Task SendPrivateAsync(string botToken, long chat, string text, CancellationToken ct)
        {
            Assert.EndsWith(new string('A', 40), botToken);
            Assert.True(chat > 0);
            Posts.Add((chat, 0, text));
            return Task.CompletedTask;
        }
        public Task TestAsync(string botToken, long chat, int thread, CancellationToken ct)
        {
            Assert.EndsWith(new string('A', 40), botToken);
            Assert.True(chat < 0 && thread > 1);
            if (thread == 99) throw new PortfolioError(502, "Fixture delivery unconfirmed.");
            return Task.CompletedTask;
        }
    }

    [PortfolioSqlFact]
    public async Task WatchlistToolUsesOnlySavedTopicAndAuthoritativeSymbolsPerExplicitRequest()
    {
            await using var s = await Scenario.CreateAsync();
            var settings = await s.Put(s.India, await s.Settings(s.India), token: s.Token);
            var dest = new TelegramOutboundTopic(s.Chat, 7, Bot(settings), Route(settings));
            using var test = await SendAsync(s.Client, s.Users.Owner, HttpMethod.Post, $"/api/portfolios/{s.India}/telegram/outbound/test", dest);
            test.EnsureSuccessStatusCode();
            var receipt = await test.Content.ReadFromJsonAsync<TelegramTopicTestResult>();
            using var saved = await SendAsync(s.Client, s.Users.Owner, HttpMethod.Put, $"/api/portfolios/{s.India}/telegram/outbound/topic",
                new TelegramOutboundSave(dest, receipt!.Receipt));
            saved.EnsureSuccessStatusCode();
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["Portfolios:AzureSwing:TenantId"]=s.Users.Owner.Tid.ToString(), ["Portfolios:AzureSwing:OwnerId"]=s.Users.Owner.Oid.ToString(),
                ["Portfolios:AzureSwing:india"]=s.India.ToString(), ["Portfolios:AzureSwing:us"]=s.Us.ToString(),
                ["Portfolios:AzureSwing:ChatPlanner"]=s.Users.Planner.Oid.ToString(), ["Portfolios:AzureSwing:Planner"]=Guid.NewGuid().ToString(),
                ["Portfolios:AzureSwing:Executor"]=s.Users.Executor.Oid.ToString(),
            }).Build();
            var clock = s.Fixture.Clock;
            var now = clock.Now;
            var day = DateOnly.FromDateTime(now.UtcDateTime).AddDays(2);
            var planId = Guid.NewGuid(); var proposalId = Guid.NewGuid();
            await using (var seed = s.Fixture.Open())
            {
                var book = await seed.Set<PaperPortfolio>().SingleAsync(p => p.Id == s.India);
                seed.Add(new PortfolioExchangeSession("india", day, now.AddDays(2), now.AddDays(2).AddHours(6), "fixture", now));
                seed.Add(new PortfolioPlan { Id=planId, PortfolioId=s.India, TargetSession=day, AsOfSession=day.AddDays(-1),
                    SnapshotId="fixture", SourceDigest="fixture", ProfileVersion=book.ProfileVersion, At=now, Active=true });
                seed.Add(new PortfolioWatchItem { Id=Guid.NewGuid(), PortfolioId=s.India, PlanId=planId, Ticker="CURRENT", Rank=1,
                    Reason="PRIVATE", FirstSession=day, LastSession=day, SetupKey="fixture", Trigger=2, MaxEntry=3, Stop=1, MaxQuantity=1 });
                seed.Add(new WatchlistProposal(proposalId,s.India,planId,s.Users.Planner.Oid,new string('A',64),new string('B',64),
                    new string('C',64),book.Revision,false,day,day,now.AddHours(1),now,
                    """[{"pick":{"ticker":"PREVIEW","reason":"PRIVATE"}}]"""));
                await seed.SaveChangesAsync();
            }
            // Use the fixture service provider so the cipher matches the encrypted fixture bot.
            var fake = new FixtureTopicSender();
            async Task<TelegramWatchlistSent> Send(Guid request, Guid? proposal = null, Guid? principal = null, Guid? portfolio = null,
                Guid? expected = null, string? outcome = null)
            {
                await using var db = s.Fixture.Open();
                var svc = new TelegramSettingsService(db, clock, s.Cipher);
                return await svc.SendWatchlistAsync(new(s.Users.Owner.Tid, principal ?? s.Users.Planner.Oid),
                    portfolio ?? s.India, new(request, proposal, expected, outcome), cfg, fake, default);
            }
            var request = Guid.NewGuid();
            Assert.Equal(404,(await Assert.ThrowsAsync<PortfolioError>(() => Send(request, principal: Guid.NewGuid()))).Status);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => Send(request, portfolio: s.Us))).Status);
            Assert.Empty(fake.Posts);
            Assert.Equal(1,(await Send(request)).Count);
            Assert.Equal((long.Parse(s.Chat,CultureInfo.InvariantCulture),7,$"[India Swing] Current watchlist for {day:yyyy-MM-dd} (1): CURRENT"),Assert.Single(fake.Posts));
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => Send(request))).Status);
            clock.Now = now.AddSeconds(6);
            Assert.Equal("preview",(await Send(Guid.NewGuid(),proposalId)).Source);
            Assert.EndsWith("(1): PREVIEW",fake.Posts[1].Text);
            clock.Now = now.AddSeconds(12);
            fake.FailAfterSend = true;
            var uncertain = Guid.NewGuid();
            Assert.Equal(502,(await Assert.ThrowsAsync<PortfolioError>(() => Send(uncertain))).Status);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(() => Send(uncertain))).Status);
            Assert.Equal(3,fake.Posts.Count);
            fake.FailAfterSend = false;
            clock.Now = now.AddSeconds(18);
            Assert.Equal(1, (await Send(Guid.NewGuid(),expected:planId,outcome:"no_new_picks")).Count);
            Assert.Contains("(1): CURRENT",fake.Posts[^1].Text);
            Assert.EndsWith("no new picks.",fake.Posts[^1].Text);
            clock.Now = now.AddSeconds(24);
            Assert.Equal(409,(await Assert.ThrowsAsync<PortfolioError>(()=>Send(Guid.NewGuid(),expected:Guid.NewGuid(),outcome:"updated"))).Status);
            Assert.Equal(4,fake.Posts.Count);
            Assert.All(fake.Posts, p => Assert.DoesNotContain("PRIVATE",p.Text));
    }

    [Theory]
    [InlineData(-1001234L, 7, true, true, true)]
    [InlineData(-1001235L, 7, true, true, false)]
    [InlineData(-1001234L, 8, true, true, false)]
    [InlineData(-1001234L, 7, false, true, false)]
    [InlineData(-1001234L, 7, true, false, false)]
    public void DirectTestRequiresExactTelegramForumAndThread(long chat, int thread, bool forum, bool topic, bool expected)
    {
        var response = JsonSerializer.SerializeToElement(new { ok = true, result = new { is_topic_message = topic,
            message_thread_id = thread, chat = new { id = chat, type = "supergroup", is_forum = forum } } });
        Assert.Equal(expected, TelegramTopicTestSender.CorrectDestination(response, -1001234, 7));
    }

    [PortfolioSqlFact]
    public async Task OutboundTestIsNotABindingUntilOwnerConfirmsAndNeverEnablesListenerDelivery()
    {
        await using var s = await Scenario.CreateAsync();
        var settings = await s.Put(s.India, await s.Settings(s.India), token: s.Token);
        var dest = new TelegramOutboundTopic(s.Chat, 7, Bot(settings), Route(settings));
        string Path(Guid id, string op) => $"/api/portfolios/{id}/telegram/outbound/{op}";
        async Task<string> Test(TelegramOutboundTopic d)
        {
            using var r = await SendAsync(s.Client, s.Users.Owner, HttpMethod.Post, Path(s.India, "test"), d);
            r.EnsureSuccessStatusCode();
            var data = await r.Content.ReadFromJsonAsync<JsonElement>();
            Fields(data, "receipt", "expiresAt");
            return data.GetProperty("receipt").GetString()!;
        }
        await s.Denied(s.Users.Owner with { Oid = Guid.NewGuid() }, HttpMethod.Post, Path(s.India, "test"), dest, HttpStatusCode.NotFound);
        await s.Denied(s.Users.Owner, HttpMethod.Post, Path(s.India, "test"), dest with { MessageThreadId=1 }, HttpStatusCode.BadRequest);
        await s.Denied(s.Users.Owner, HttpMethod.Post, Path(s.India, "test"), dest with { MessageThreadId=99 }, HttpStatusCode.BadGateway);
        Assert.Equal(JsonValueKind.Null, (await s.Settings(s.India)).GetProperty("chatId").ValueKind);
        s.Fixture.Clock.Now = s.Fixture.Clock.Now.AddSeconds(31);
        var receipt = await Test(dest);
        await s.Denied(s.Users.Owner, HttpMethod.Post, Path(s.India, "test"), dest, HttpStatusCode.TooManyRequests);
        var save = new TelegramOutboundSave(dest, receipt);
        await s.Denied(s.Users.Owner, HttpMethod.Put, Path(s.India, "topic"), save with { Destination=dest with { MessageThreadId=8 } }, HttpStatusCode.Conflict);
        await s.Denied(s.Users.Owner, HttpMethod.Put, Path(s.Us, "topic"), save, HttpStatusCode.Conflict);
        s.Fixture.Clock.Now = s.Fixture.Clock.Now.AddMinutes(11);
        await s.Denied(s.Users.Owner, HttpMethod.Put, Path(s.India, "topic"), save, HttpStatusCode.Conflict);
        save = save with { Receipt = await Test(dest) };
        using var success = await SendAsync(s.Client, s.Users.Owner, HttpMethod.Put, Path(s.India, "topic"), save);
        Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
        var saved = await s.Settings(s.India);
        Assert.Equal(dest.ChatId, saved.GetProperty("chatId").GetString());
        Assert.Equal(dest.MessageThreadId, saved.GetProperty("messageThreadId").GetInt32());
        Assert.False(saved.GetProperty("linked").GetBoolean());
        Assert.False(saved.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("heartbeatAt").ValueKind);
        await s.Denied(s.Users.Owner, HttpMethod.Put, Path(s.India, "topic"), save, HttpStatusCode.Conflict);
        var us = await s.Settings(s.Us);
        await s.Denied(s.Users.Owner, HttpMethod.Post, Path(s.Us, "test"), dest with { RouteVersion=Route(us) }, HttpStatusCode.Conflict);
        using var clear = await SendAsync(s.Client, s.Users.Owner, HttpMethod.Post, Path(s.India, "topic/remove"),
            new TelegramTopicVersions(Bot(saved), Route(saved)));
        Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await s.Settings(s.India)).GetProperty("chatId").ValueKind);
    }
}
