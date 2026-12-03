using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService
{
    internal async Task<TelegramPaperNotification> DeliverNativePaperAsync(PortfolioActor actor, Guid id,
        SwingRunResult run, IConfiguration config, PortfolioService portfolios, ITelegramTopicTestSender sender,
        CancellationToken ct)
    {
        if (actor.NativeScheduleVersion is not > 0) throw Missing();
        var book = await RequirePaperChatAsync(actor, id, config, ct);
        if (run.Telegram is not { } notification) return new("unconfirmed", false, []);
        if (notification.DeliveryIds.Count == 0) return notification;
        return await DeliverPaperCoreAsync(book, notification, portfolios, sender, ct);
    }

    public async Task<TelegramPaperNotification> DeliverSavedPaperAsync(PortfolioActor actor, Guid id, Guid runId,
        IConfiguration config, PortfolioService portfolios, ITelegramTopicTestSender sender, CancellationToken ct)
    {
        var book = await RequirePaperChatAsync(actor, id, config, ct);
        if (actor.ScheduleJobId.HasValue || actor.WatchlistRunId.HasValue || actor.NativeScheduleVersion.HasValue)
            throw Invalid("Saved paper notification delivery accepts no invocation guards.");
        var tick = await db.Set<PortfolioTick>().AsNoTracking()
            .SingleOrDefaultAsync(t => t.PortfolioId == id && t.RequestId == runId, ct)
            ?? throw new PortfolioError(404, "Saved paper run was not found.");
        if (tick.ResultJson is null)
            throw new PortfolioError(409, "Saved paper run has no immutable result.");
        SwingRunResult? run;
        try
        {
            run = JsonSerializer.Deserialize<SwingRunResult>(tick.ResultJson);
        }
        catch (JsonException)
        {
            throw new PortfolioError(409, "Saved paper run result is invalid.");
        }
        if (run is null || run.RunId != runId || run.Session != tick.Session ||
            run.Slot != tick.Slot || run.WindowStart != tick.WindowStart)
            throw new PortfolioError(409, "Saved paper run result does not match its tick.");
        var rows = await db.Set<TelegramDelivery>().AsNoTracking()
            .Where(d => d.PortfolioId == id && d.Kind == "swing" && d.CreatedAt == tick.At).ToArrayAsync(ct);
        if (rows.Length == 0)
            throw new PortfolioError(409, "Saved paper run has no existing Telegram notifications.");

        // The persisted rows bound the original part count; never regenerate message text or guess a part limit.
        var deliveries = new List<Guid>(rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var part = rows.SingleOrDefault(d => d.ReceiptId == PaperPartReceipt(runId, i))
                ?? throw new PortfolioError(409, "Saved paper notification parts do not match the run.");
            deliveries.Add(part.Id);
        }
        if (run.Telegram?.DeliveryIds is { Count: > 0 } savedIds && !savedIds.SequenceEqual(deliveries))
            throw new PortfolioError(409, "Saved paper notification IDs do not match the persisted deliveries.");
        var notification = run.Telegram is { } saved
            ? saved with { DeliveryIds = deliveries }
            : new TelegramPaperNotification("pending", false, deliveries);
        return await DeliverPaperCoreAsync(book, notification, portfolios, sender, ct);
    }

    private async Task<PaperPortfolio> RequirePaperChatAsync(PortfolioActor actor, Guid id,
        IConfiguration config, CancellationToken ct)
    {
        var book = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (book is null || book.TenantId != actor.TenantId ||
            book.Archived || AzureSwingBinding.For(config, book)?.ChatPlanner != actor.PrincipalId) throw Missing();
        return book;
    }

    private static Guid PaperPartReceipt(Guid runId, int part)
    {
        // Match PortfolioService's immutable telegram-swing-part/v1 receipt identity.
        return part == 0 ? runId : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"telegram-swing-part/v1:{runId:D}:{part}"))).AsSpan(0, 16));
    }

    private async Task<TelegramPaperNotification> DeliverPaperCoreAsync(PaperPortfolio book,
        TelegramPaperNotification notification, PortfolioService portfolios, ITelegramTopicTestSender sender,
        CancellationToken ct)
    {
        var id = book.Id;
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
