using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService
{
    internal async Task<TelegramPaperNotification> DeliverNativePaperAsync(PortfolioActor actor, Guid id,
        SwingRunResult run, IConfiguration config, PortfolioService portfolios, ITelegramTopicTestSender sender,
        CancellationToken ct)
    {
        var book = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (actor.NativeScheduleVersion is not > 0 || book is null || book.TenantId != actor.TenantId ||
            book.Archived || AzureSwingBinding.For(config, book)?.ChatPlanner != actor.PrincipalId) throw Missing();
        if (run.Telegram is not { } notification) return new("unconfirmed", false, []);
        if (notification.DeliveryIds.Count == 0) return notification;
        var owner = new PortfolioActor(book.TenantId, book.OwnerId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        db.ChangeTracker.Clear();
        foreach (var deliveryId in notification.DeliveryIds)
        {
            Guid integrationId, leaseId;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var bot = await LockBotAsync(owner, ct);
                var d = await db.Set<TelegramDelivery>().FromSqlInterpolated($"""
                    SELECT * FROM [portfolio].[TelegramOutbox] WITH (UPDLOCK, ROWLOCK)
                    WHERE [Id]={deliveryId} AND [PortfolioId]={id} AND [Kind]='swing'
                    """).SingleOrDefaultAsync(ct) ?? throw Missing();
                if (d.Status == "sent") continue;
                var now = clock.GetUtcNow();
                if (d.Status == "sending" && d.LeaseUntil <= now)
                {
                    d.Status = "uncertain";
                    d.LeaseUntil = null;
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return notification with { Status = "uncertain", Sent = false };
                }
                if (d.Status == "pending" && d.Attempts > 0 && d.AvailableAt > now)
                    return notification with { Status = "pending", Sent = false };
                if (d.Status != "pending" && !(d.Status == "claimed" && d.LeaseUntil <= now))
                    return notification with { Status = d.Status, Sent = false };
                var route = await portfolios.TelegramDestinationAsync(id, "swing", ct);
                if (bot is null || route != new PortfolioService.OutboxDestination(d.IntegrationId,
                    d.BotVersion, d.BindingVersion, d.ChatId, d.ThreadId) || bot.IntegrationId != d.IntegrationId)
                {
                    d.Status = "canceled";
                    d.LeaseUntil = null;
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return notification with { Status = "canceled", Sent = false };
                }
                // Persist send clearance before I/O; a crash must never make this message reclaimable.
                d.Status = "sending";
                d.Attempts++;
                d.LeaseId = leaseId = Guid.NewGuid();
                d.LeaseUntil = now.AddMinutes(2);
                integrationId = d.IntegrationId;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
            await using var sendTx = await db.Database.BeginTransactionAsync(ct);
            var currentBot = await LockBotAsync(owner, ct);
            var delivery = await portfolios.LockDeliveryAsync(integrationId, deliveryId, leaseId, ct);
            if (delivery.Status != "sending" || delivery.LeaseUntil <= clock.GetUtcNow())
                return notification with { Status = "uncertain", Sent = false };
            var currentRoute = await portfolios.TelegramDestinationAsync(id, "swing", ct);
            if (currentBot is null || currentBot.IntegrationId != integrationId ||
                currentRoute != new PortfolioService.OutboxDestination(delivery.IntegrationId, delivery.BotVersion,
                    delivery.BindingVersion, delivery.ChatId, delivery.ThreadId))
                delivery.Status = "canceled";
            else
            {
                try
                {
                    // Hold the shared bot/binding lock through the single bounded send.
                    await sender.SendFormattedAsync(cipher.Unprotect(currentBot), delivery.ChatId,
                        delivery.ThreadId, TelegramMessageFormatting.Render(delivery.Message), deadline.Token);
                    delivery.Status = "sent";
                    delivery.SentAt = clock.GetUtcNow();
                }
                catch (PortfolioError e) when (e.Status is 422 or 502 or 503)
                {
                    delivery.Status = "uncertain";
                }
            }
            delivery.LeaseUntil = null;
            await db.SaveChangesAsync(ct);
            await sendTx.CommitAsync(ct);
            if (delivery.Status != "sent")
                return notification with { Status = delivery.Status, Sent = false };
        }
        return notification with { Status = "sent", Sent = true };
    }
}
