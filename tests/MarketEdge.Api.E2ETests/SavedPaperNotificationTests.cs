using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class SavedPaperNotificationTests
{
    private static readonly Guid LegacyRunId = Guid.Parse("248570f8-4030-41cf-8d58-c3a03c142b59");
    private static readonly DateTimeOffset CommittedAt = DateTimeOffset.Parse("2026-12-02T20:30:10.095735Z");

    [PortfolioSqlFact]
    public async Task LegacyReceiptRecoversAfterScheduleDisabledWithoutChangingAnyPaperState()
    {
        await using var s = await SeedAsync();
        var before = await s.PaperStateAsync();
        Assert.False((await s.Db.Set<SwingSchedule>().SingleAsync(t => t.PortfolioId == s.Id)).Enabled);
        Assert.True(s.Fixture.Clock.Now > CommittedAt.AddDays(1));
        Assert.False(await s.Db.Set<PortfolioExchangeSession>().AnyAsync(t =>
            t.Market == "india" && t.Open <= s.Fixture.Clock.Now && t.Close > s.Fixture.Clock.Now));

        var sent = await s.RecoverAsync();
        Assert.Equal("sent", sent.Status);
        Assert.True(sent.Sent);
        Assert.Equal(s.DeliveryIds, sent.DeliveryIds);
        var replay = await s.RecoverAsync();
        Assert.Equal("sent", replay.Status);
        Assert.True(replay.Sent);
        Assert.Equal(sent.DeliveryIds, replay.DeliveryIds);
        Assert.Equal(before, await s.PaperStateAsync());
        var message = Assert.Single(s.Sender.Messages);
        Assert.Equal(s.Messages[0].Replace("**", ""), message.Text);
        Assert.Equal(17, message.Thread);
        Assert.Contains(Assert.Single(s.Sender.Formatted).Entities, e =>
            e.Type == "bold" && message.Text.Substring(e.Offset, e.Length) == "Saved paper run");
        var delivery = await s.Db.Set<TelegramDelivery>().AsNoTracking().SingleAsync(d => d.PortfolioId == s.Id);
        Assert.Equal(LegacyRunId, delivery.ReceiptId);
        Assert.Equal(CommittedAt, delivery.CreatedAt);
        Assert.Equal(1, delivery.Attempts);
        Assert.Equal(s.Messages[0], delivery.Message);
        Assert.Null((await s.Db.Set<TelegramOwnerBot>().AsNoTracking()
            .SingleAsync(b => b.OwnerId == s.Owner.PrincipalId)).ListenerId);
    }

    [PortfolioSqlFact]
    public async Task AmbiguousSenderFailureNeverRetriesOrReplaysThePaperRun()
    {
        await using var s = await SeedAsync();
        s.Sender.Fail = true;
        var before = await s.PaperStateAsync();
        var first = await s.RecoverAsync();
        Assert.Equal("uncertain", first.Status);
        Assert.False(first.Sent);
        s.Fixture.Clock.Now = s.Fixture.Clock.Now.AddDays(1);
        Assert.Equal("uncertain", (await s.RecoverAsync()).Status);
        Assert.Single(s.Sender.Messages);
        Assert.Equal(before, await s.PaperStateAsync());
        Assert.Equal(1, (await s.Db.Set<TelegramDelivery>().AsNoTracking()
            .SingleAsync(d => d.PortfolioId == s.Id)).Attempts);
    }

    [PortfolioSqlFact]
    public async Task ExistingUncertainSentClaimsAndBackoffAreNeverResent()
    {
        foreach (var state in new[] { "uncertain", "sent", "claimed", "sending", "expired_sending", "backoff", "failed", "canceled" })
        {
            await using var s = await SeedAsync();
            var row = await s.Db.Set<TelegramDelivery>().SingleAsync(d => d.PortfolioId == s.Id);
            row.Status = state switch { "expired_sending" => "sending", "backoff" => "pending", _ => state };
            row.Attempts = 2;
            if (state == "sent") row.SentAt = CommittedAt;
            if (state is "claimed" or "sending" or "expired_sending")
            {
                row.LeaseId = Guid.NewGuid();
                row.LeaseUntil = s.Fixture.Clock.Now.AddMinutes(state == "expired_sending" ? -1 : 2);
            }
            if (state == "backoff") row.AvailableAt = s.Fixture.Clock.Now.AddMinutes(2);
            await s.Db.SaveChangesAsync();
            var before = await s.PaperStateAsync();
            var expected = state switch { "expired_sending" => "uncertain", "backoff" => "pending", _ => state };
            Assert.Equal(expected, (await s.RecoverAsync()).Status);
            Assert.Equal(expected, (await s.RecoverAsync()).Status);
            Assert.Empty(s.Sender.Messages);
            Assert.Equal(before, await s.PaperStateAsync());
            Assert.Equal(2, (await s.Db.Set<TelegramDelivery>().AsNoTracking()
                .SingleAsync(d => d.PortfolioId == s.Id)).Attempts);
        }
    }

    [PortfolioSqlFact]
    public async Task OnlyTheBoundOwnerChatIdentityAndExactBookCanRecover()
    {
        await using var s = await SeedAsync();
        foreach (var actor in new[] { s.Owner, s.Chat with { TenantId = Guid.NewGuid() },
            s.Chat with { PrincipalId = Guid.NewGuid() },
            s.Chat with { PrincipalId = Guid.Parse(s.Config["Portfolios:AzureSwing:Executor"]!) } })
            Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => s.DeliverAsync(actor))).Status);
        var other = (await s.Service.CreateAsync(s.Owner,
            new("Foreign book", "india", 100, null, "fixture"), default)).Id;
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => s.Telegram.DeliverSavedPaperAsync(
            s.Chat, other, LegacyRunId, s.Config, s.Service, s.Sender, default))).Status);
        Assert.Empty(s.Sender.Messages);
    }

    [PortfolioSqlFact]
    public async Task MissingTickOrOutboxIsExplicitlyRejectedWithoutReplacementMessages()
    {
        await using var s = await SeedAsync(parts: 0);
        var missing = await Assert.ThrowsAsync<PortfolioError>(() => s.Telegram.DeliverSavedPaperAsync(
            s.Chat, s.Id, Guid.NewGuid(), s.Config, s.Service, s.Sender, default));
        Assert.Equal(404, missing.Status);
        var noOutbox = await Assert.ThrowsAsync<PortfolioError>(() => s.RecoverAsync());
        Assert.Equal(409, noOutbox.Status);
        Assert.Contains("no existing Telegram", noOutbox.Message);
        Assert.False(await s.Db.Set<TelegramDelivery>().AnyAsync(d => d.PortfolioId == s.Id));
        Assert.Single(await s.Db.Set<PortfolioTick>().Where(t => t.PortfolioId == s.Id).ToArrayAsync());
        Assert.Empty(s.Sender.Messages);
    }

    [PortfolioSqlFact]
    public async Task ImmutableReceiptMustMatchEverySavedTickIdentityField()
    {
        Func<SwingRunResult, SwingRunResult>[] corruptions = [
            r => r with { RunId = Guid.NewGuid() },
            r => r with { Session = r.Session.AddDays(1) },
            r => r with { Slot = "morning" },
            r => r with { WindowStart = r.WindowStart!.Value.AddMinutes(5) }
        ];
        foreach (var corrupt in corruptions)
        {
            await using var s = await SeedAsync(changeResult: corrupt);
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => s.RecoverAsync())).Status);
            Assert.Empty(s.Sender.Messages);
        }
    }

    [PortfolioSqlFact]
    public async Task SavedDeliveryIdsMustMatchThePersistedCanonicalParts()
    {
        await using (var valid = await SeedAsync(includeIds: true))
        {
            Assert.Equal("sent", (await valid.RecoverAsync()).Status);
            Assert.Single(valid.Sender.Messages);
        }
        await using var invalid = await SeedAsync(includeIds: true, changeResult:
            r => r with { Telegram = r.Telegram! with { DeliveryIds = [Guid.NewGuid()] } });
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => invalid.RecoverAsync())).Status);
        Assert.Empty(invalid.Sender.Messages);
    }

    [PortfolioSqlFact]
    public async Task MatchingRunIdCannotRecoverRowsFromAnotherTimeKindOrNoncanonicalPart()
    {
        foreach (var corruption in new[] { "time", "kind", "receipt", "multipart" })
        {
            await using var s = await SeedAsync(parts: corruption == "multipart" ? 2 : 1);
            var row = await s.Db.Set<TelegramDelivery>().SingleAsync(d => d.Id == s.DeliveryIds.Last());
            if (corruption == "time") row.CreatedAt = row.CreatedAt.AddTicks(1);
            else if (corruption == "kind") row.Kind = "plan";
            else row.ReceiptId = Guid.NewGuid();
            await s.Db.SaveChangesAsync();
            Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => s.RecoverAsync())).Status);
            Assert.Empty(s.Sender.Messages);
        }
    }

    [PortfolioSqlFact]
    public async Task LegacyMultipartUsesCanonicalOrderAndSendsEachSavedPartOnlyOnce()
    {
        await using var s = await SeedAsync(parts: 3);
        var first = await s.RecoverAsync();
        Assert.Equal("sent", first.Status);
        Assert.Equal(s.DeliveryIds, first.DeliveryIds);
        Assert.Equal("sent", (await s.RecoverAsync()).Status);
        Assert.Equal(s.Messages.Select(m => m.Replace("**", "")), s.Sender.Messages.Select(m => m.Text));
        var rows = await s.Db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == s.Id).ToArrayAsync();
        Assert.Equal(3, rows.Length);
        Assert.All(rows, d => { Assert.Equal("sent", d.Status); Assert.Equal(1, d.Attempts); });
    }

    [PortfolioSqlFact]
    public async Task AStaleSavedTopicIsCanceledAndNeverRerouted()
    {
        await using var s = await SeedAsync();
        var topic = await s.Db.Set<TelegramPortfolioTopic>().SingleAsync(t => t.PortfolioId == s.Id);
        topic.RouteVersion++;
        topic.MessageThreadId++;
        await s.Db.SaveChangesAsync();
        Assert.Equal("canceled", (await s.RecoverAsync()).Status);
        Assert.Equal("canceled", (await s.RecoverAsync()).Status);
        Assert.Empty(s.Sender.Messages);
        var row = await s.Db.Set<TelegramDelivery>().AsNoTracking().SingleAsync(d => d.PortfolioId == s.Id);
        Assert.Equal(17, row.ThreadId);
        Assert.Equal(0, row.Attempts);
    }

    [PortfolioSqlFact]
    public async Task RecoveryRejectsInvocationGuardsAndDoesNotSynthesizeANativeVersion()
    {
        await using var s = await SeedAsync();
        foreach (var actor in new[] { s.Chat with { NativeScheduleVersion = 1 },
            s.Chat with { WatchlistRunId = Guid.NewGuid() }, s.Chat with { ScheduleJobId = Guid.NewGuid() } })
            Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => s.DeliverAsync(actor))).Status);
        var run = JsonSerializer.Deserialize<SwingRunResult>(s.ResultJson)!;
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => s.Telegram.DeliverNativePaperAsync(
            s.Chat, s.Id, run, s.Config, s.Service, s.Sender, default))).Status);
        Assert.Empty(s.Sender.Messages);
    }

    [Fact]
    public async Task EndpointIsPlanningOnlyAndRejectsBodiesQueriesAndInvocationHeaders()
    {
        var method = typeof(PortfolioAgentController).GetMethod(nameof(PortfolioAgentController.DeliverPaperNotification))!;
        Assert.Equal(PortfolioIdentity.Planning, Assert.Single(method.GetCustomAttributes(
            typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>()).Policy);
        Assert.Equal("paper-notifications/{runId:guid}/deliver", Assert.Single(method.GetCustomAttributes(
            typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>()).Template);
        foreach (var input in new[] { "body", "unknown_length_body", "query", "Transfer-Encoding", "X-MarketEdge-Schedule-Job",
            "X-MarketEdge-Watchlist-Run", "X-MarketEdge-Native-Schedule-Version" })
        {
            var http = new DefaultHttpContext();
            if (input == "body") http.Request.ContentLength = 1;
            else if (input == "unknown_length_body") http.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            else if (input == "query") http.Request.QueryString = new("?receipt=caller");
            else http.Request.Headers[input] = "caller";
            var controller = new PortfolioAgentController(null!, null!, null!, null!) {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
            Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() =>
                controller.DeliverPaperNotification(Guid.NewGuid(), LegacyRunId, null!, null!, default))).Status);
        }
    }

    private static async Task<SavedRun> SeedAsync(int parts = 1, bool includeIds = false,
        Func<SwingRunResult, SwingRunResult>? changeResult = null)
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        fixture.Clock.Now = CommittedAt;
        var db = fixture.Open();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var chat = owner with { PrincipalId = Guid.NewGuid() };
        var id = (await new PortfolioService(db, fixture.Clock).CreateAsync(owner,
            new("Saved notification fixture", "india", 1000, null, "fixture"), default)).Id;
        var config = NativePaperDeliveryTests.Configuration(owner, chat, id, "india");
        var cipher = new TelegramTokenCipher(config);
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, owner, id);
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.OwnerId == owner.PrincipalId);
        bot.Ciphertext = cipher.Protect(bot, $"{bot.BotUserId}:{new string('F', 35)}");
        var ids = Enumerable.Range(0, parts).Select(_ => Guid.NewGuid()).ToArray();
        var messages = Enumerable.Range(0, parts).Select(i =>
            $"**[India Swing]**\n\n**Saved paper run** {LegacyRunId:D}, part {i + 1}.\nImmutable original snapshot.").ToArray();
        for (var i = parts - 1; i >= 0; i--)
        {
            var receipt = i == 0 ? LegacyRunId : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
                FormattableString.Invariant($"telegram-swing-part/v1:{LegacyRunId:D}:{i}"))).AsSpan(0, 16));
            db.Add(new TelegramDelivery {
                Id = ids[i], PortfolioId = id, IntegrationId = bot.IntegrationId, Kind = "swing", ReceiptId = receipt,
                BotVersion = bot.BotVersion, BindingVersion = 1, ChatId = bot.GroupId!.Value, ThreadId = 17,
                CreatedAt = CommittedAt, AvailableAt = CommittedAt.AddMilliseconds(i), Message = messages[i]
            });
        }
        var session = new DateOnly(2026, 12, 2);
        var window = DateTimeOffset.Parse("2026-12-02T20:30:00Z");
        var run = new SwingRunResult("processed", LegacyRunId, session, window, "manual", 2,
            [new("skip", "no_current_plan")], includeIds ? new("pending", false, ids) : null);
        var json = JsonSerializer.Serialize(changeResult?.Invoke(run) ?? run);
        db.Add(new PortfolioTick(id, LegacyRunId, session, "manual", CommittedAt, window, json));
        var positionId = Guid.NewGuid();
        db.Add(new PortfolioPosition {
            Id = positionId, PortfolioId = id, Ticker = "SAVED", Quantity = 1, Entry = 100, InitialStop = 90,
            CurrentStop = 95, EntryCost = 100.1m, OpenedAt = CommittedAt.AddDays(-1), LastPrice = 105, Source = "kite"
        });
        db.Add(new PortfolioFill(Guid.NewGuid(), id, positionId, Guid.NewGuid(), "buy", 1, 100, .1m,
            "kite", CommittedAt.AddDays(-1), CommittedAt.AddDays(-1)));
        db.Add(new PortfolioCashEntry(Guid.NewGuid(), id, Guid.NewGuid(), "buy", -100.1m, CommittedAt.AddDays(-1), "fixture"));
        db.Add(new SwingSchedule { PortfolioId = id, Enabled = false, Version = 2,
            PostCloseDelayMinutes = 60, ChangedAt = CommittedAt.AddDays(1) });
        await db.SaveChangesAsync();
        fixture.Clock.Now = CommittedAt.AddDays(10);
        return new(fixture, db, owner, chat, id, config, new PortfolioService(db, fixture.Clock, config),
            new TelegramSettingsService(db, fixture.Clock, cipher), new(), ids, messages, json);
    }

    private sealed record SavedRun(SwingPortfolioPaperFlowFixture Fixture, MarketEdgeDbContext Db,
        PortfolioActor Owner, PortfolioActor Chat, Guid Id, IConfiguration Config, PortfolioService Service,
        TelegramSettingsService Telegram, NativePaperDeliveryTests.Sender Sender, Guid[] DeliveryIds,
        string[] Messages, string ResultJson) : IAsyncDisposable
    {
        internal Task<TelegramPaperNotification> DeliverAsync(PortfolioActor actor) =>
            Telegram.DeliverSavedPaperAsync(actor, Id, LegacyRunId, Config, Service, Sender, default);

        internal Task<TelegramPaperNotification> RecoverAsync()
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("tid", Chat.TenantId.ToString()), new Claim("oid", Chat.PrincipalId.ToString()),
                new Claim("idtyp", "app"), new Claim("roles", "Portfolio.Plan")
            }, "fixture")) };
            var controller = new PortfolioAgentController(Service, new SwingPortfolioContextService(Db), Config,
                new AuthOptions { Enabled = true }) {
                ControllerContext = new ControllerContext { HttpContext = http,
                    ActionDescriptor = new ControllerActionDescriptor { ActionName = "DeliverPaperNotification" } }
            };
            return controller.DeliverPaperNotification(Id, LegacyRunId, Telegram, Sender, default);
        }

        internal async Task<string> PaperStateAsync() => JsonSerializer.Serialize(new {
            Book = await Db.Set<PaperPortfolio>().AsNoTracking().SingleAsync(p => p.Id == Id),
            Ticks = await Db.Set<PortfolioTick>().AsNoTracking().Where(t => t.PortfolioId == Id).OrderBy(t => t.RequestId).ToArrayAsync(),
            Fills = await Db.Set<PortfolioFill>().AsNoTracking().Where(f => f.PortfolioId == Id).OrderBy(f => f.Id).ToArrayAsync(),
            Positions = await Db.Set<PortfolioPosition>().AsNoTracking().Where(p => p.PortfolioId == Id).OrderBy(p => p.Id).ToArrayAsync(),
            Cash = await Db.Set<PortfolioCashEntry>().AsNoTracking().Where(c => c.PortfolioId == Id).OrderBy(c => c.Id).ToArrayAsync(),
            Schedules = await Db.Set<SwingSchedule>().AsNoTracking().Where(s => s.PortfolioId == Id).ToArrayAsync(),
            Jobs = await Db.Set<SwingScheduleJob>().AsNoTracking().Where(j => j.PortfolioId == Id).OrderBy(j => j.Id).ToArrayAsync()
        });

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
