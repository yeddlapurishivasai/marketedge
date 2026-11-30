using MarketEdge.Api.Models;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed partial class TelegramOutboxSqlTests
{
    internal static async Task<Guid> EnableTestTopicAsync(MarketEdgeDbContext db, PortfolioActor owner, Guid id)
    {
        var botId = Random.Shared.NextInt64(1000000000, 1000000000000);
        var bot = new TelegramOwnerBot { TenantId = owner.TenantId, OwnerId = owner.PrincipalId, IntegrationId = Guid.NewGuid(),
            BotVersion = 1, BotUserId = botId, Ciphertext = [1], GroupId = -botId, LinkedSenderId = 7001 };
        db.Add(bot);
        db.Add(new TelegramPortfolioTopic { PortfolioId = id, TenantId = owner.TenantId, OwnerId = owner.PrincipalId,
            Enabled = true, RouteVersion = 1, ChatId = bot.GroupId, MessageThreadId = 17, NotifyPlans = true, NotifyTrades = true });
        await db.SaveChangesAsync();
        return bot.IntegrationId;
    }

    private static async Task ChangeTestTopicAsync(MarketEdgeDbContext db, Guid id)
    {
        var topic = await db.Set<TelegramPortfolioTopic>().SingleAsync(t => t.PortfolioId == id);
        topic.RouteVersion++;
        topic.MessageThreadId = 18;
        await db.SaveChangesAsync();
    }

    [PortfolioSqlFact]
    public async Task OfflineQueueIsScopedDeduplicatedAndRecoversOnlyProvablyUnsentMessages()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.Open();
        var api = new PortfolioService(db, fixture.Clock);
        var id = (await api.CreateAsync(owner, new("Outbox fixture", "india", 100, null, "fixture"), default)).Id;
        var request = new TelegramTestRequest(Guid.NewGuid());
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => api.QueueTelegramTestAsync(owner, id, request, default))).Status);
        await EnableTestTopicAsync(db, owner, id);
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.OwnerId == owner.PrincipalId && b.TenantId == owner.TenantId);
        var listener = Guid.NewGuid();
        bot.ListenerId = listener;
        var cipher = new TelegramTokenCipher(new ConfigurationBuilder().Build());
        TelegramOutboxLease Lease(MarketEdgeDbContext scope) =>
            new(new TelegramSettingsService(scope, fixture.Clock, cipher), owner, listener, 1);
        async Task Beat()
        {
            bot.HeartbeatAt = fixture.Clock.Now;
            await db.SaveChangesAsync();
        }
        await Beat();
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() =>
            api.TelegramDeliverySummaryAsync(owner with { PrincipalId = Guid.NewGuid() }, id, default))).Status);

        async Task<TelegramDeliveryClaim?> Claim()
        {
            await using var scope = fixture.Open();
            return await new PortfolioService(scope, fixture.Clock).ClaimTelegramDeliveryAsync(Lease(scope), default);
        }
        Task<TelegramDeliverySend?> Begin(TelegramDeliveryClaim c) =>
            api.BeginTelegramDeliveryAsync(Lease(db), c.DeliveryId, new(c.LeaseId), default);
        Task Ack(TelegramDeliveryClaim c, string outcome, int? after = null) =>
            api.AckTelegramDeliveryAsync(Lease(db), c.DeliveryId, new(c.LeaseId, outcome, after), default);
        async Task<TelegramTestReceipt> Queue()
        {
            await using var scope = fixture.Open();
            return await new PortfolioService(scope, fixture.Clock).QueueTelegramTestAsync(owner, id, request, default);
        }
        var receipts = await Task.WhenAll(Queue(), Queue());
        var firstId = Assert.Single(receipts.Select(r => r.DeliveryId).Distinct());
        Assert.Equal(1, (await api.TelegramDeliverySummaryAsync(owner, id, default)).Pending);
        var claims = await Task.WhenAll(Claim(), Claim());
        var abandoned = Assert.Single(claims.OfType<TelegramDeliveryClaim>());
        Assert.Equal(firstId, abandoned.DeliveryId);
        fixture.Clock.Now += TimeSpan.FromMinutes(3);
        await Beat();
        var recovered = (await Claim())!;
        Assert.NotEqual(abandoned.LeaseId, recovered.LeaseId);
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => Begin(abandoned))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => api.BeginTelegramDeliveryAsync(
            Lease(db) with { ListenerId = Guid.NewGuid() }, firstId, new(recovered.LeaseId), default))).Status);
        var send = await Begin(recovered);
        Assert.NotNull(send);
        Assert.Equal(id, send.PortfolioId);
        Assert.Equal(1, send.RouteVersion);
        Assert.Equal(1, send.BotVersion);
        Assert.Equal(bot.GroupId, send.ChatId);
        Assert.Equal(17, send.MessageThreadId);
        Assert.Equal("[India Swing] Test notification from MarketEdge.", send.Text);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Begin(recovered))).Status);
        await Ack(recovered, "retry", 120);
        await Ack(recovered, "retry", 120); // lost ack reply
        Assert.Null(await Claim());
        fixture.Clock.Now += TimeSpan.FromSeconds(119);
        await Beat();
        Assert.Null(await Claim());
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        var retry = (await Claim())!;
        // A fresh worker scope observes the newly issued lease, not an earlier tracked claim.
        foreach (var tracked in db.ChangeTracker.Entries<TelegramDelivery>().ToList()) tracked.State = EntityState.Detached;
        Assert.NotNull(await Begin(retry));
        fixture.Clock.Now += TimeSpan.FromMinutes(3); // crashed after begin: potentially sent
        await Beat();
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Ack(retry, "retry"))).Status);
        Assert.Null(await Claim());
        Assert.Equal(1, (await api.TelegramDeliverySummaryAsync(owner, id, default)).Uncertain);
        request = new(Guid.NewGuid());
        await Queue();
        var second = (await Claim())!;
        await Begin(second);
        await Ack(second, "sent");
        await Ack(second, "sent");
        var summary = await api.TelegramDeliverySummaryAsync(owner, id, default);
        Assert.Equal(fixture.Clock.Now, summary.LastSuccessAt);
        Assert.Equal(0, summary.Pending);

        request = new(Guid.NewGuid());
        await Queue();
        var third = (await Claim())!;
        await ChangeTestTopicAsync(db, id);
        Assert.Null(await Begin(third)); // cannot leak the old receipt into the new topic
        Assert.Null(await Claim());
        Assert.Equal("canceled", (await api.QueueTelegramTestAsync(owner, id, request, default)).Status);
        request = new(Guid.NewGuid());
        await Queue();
        var permanent = (await Claim())!;
        var rebound = await Begin(permanent);
        Assert.NotNull(rebound);
        Assert.Equal(id, rebound.PortfolioId);
        Assert.Equal(2, rebound.RouteVersion);
        Assert.Equal(18, rebound.MessageThreadId);
        await Ack(permanent, "failed");
        summary = await api.TelegramDeliverySummaryAsync(owner, id, default);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(1, summary.Uncertain);
    }
}
