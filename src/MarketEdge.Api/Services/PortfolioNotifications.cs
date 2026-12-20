using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Services.Scalping;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private async Task EnqueueWorkerReviewAsync(PaperPortfolio row, WatchlistReviewResult result, Guid eventId,
        bool awaitingOpen, DateTimeOffset now, CancellationToken ct)
    {
        var day = result.TargetSession;
        var plans = await ActiveItems(row, day, now).AsNoTracking()
            .OrderBy(w => w.ReviewPriority ?? w.Rank).ThenBy(w => w.Ticker)
            .Select(w => new TelegramWatchlistPlan(w.Ticker, w.Trigger, w.MaxEntry, w.Stop, w.MaxQuantity,
                awaitingOpen && w.FirstSession == day ? null : w.FirstSession, w.LastSession,
                w.ReviewState == "unreviewed" ? w.Status : w.ReviewState)).ToArrayAsync(ct);
        var text = TelegramPortfolioMessages.Watchlist(row.Market, awaitingOpen ? null : day, plans.Select(p => p.Ticker).ToArray(), false)
            + "\n\n" + TelegramSettingsService.FormatWatchlistRunSummary(result.RunSummary)
            + TelegramSettingsService.ReviewDetails(result)
            + "\n\n" + TelegramPortfolioMessages.WatchlistPlans(plans, row.Currency)
            + TelegramSettingsService.ReviewComplete;
        var header = FormattableString.Invariant($"**[{(row.Market == "india" ? "India" : "US")} Swing] Watchlist {(awaitingOpen ? "next trading day" : day.ToString("yyyy-MM-dd"))}**");
        await QueuePartsAsync(row, eventId, TelegramPortfolioMessages.Split(text, TelegramPortfolioMessages.TelegramLimit, header), now, ct);
    }

    private sealed record TopicBinding(Guid BindingId, Guid DestinationId, int DestinationVersion, int BotVersion);

    private Task<TopicBinding[]> ScalpBindings(PaperPortfolio row, CancellationToken ct) =>
        (from s in db.Set<PortfolioSubscription>()
         join d in db.Set<PortfolioDestination>() on s.DestinationId equals d.Id
         join b in db.Set<PortfolioBot>() on d.TenantId equals b.TenantId
         where s.PortfolioId == row.Id && s.TenantId == row.TenantId && d.TenantId == row.TenantId &&
             d.Enabled && d.BotVersion == b.Version
         select new TopicBinding(s.BindingId, d.Id, d.Version, b.Version)).ToArrayAsync(ct);

    private async Task QueueScalpEvents(PaperPortfolio row, ScalpRun run, ScalpSession state, int from,
        DateTimeOffset now, CancellationToken ct)
    {
        var frozen = run.Simulation ? JsonSerializer.Deserialize<TopicBinding[]>(run.Bindings)
            ?? throw Conflict("Missing simulation topic snapshot.") : null;
        for (var i = from; i < state.Events.Count; i++)
        {
            var e = state.Events[i];
            if (e.Message == null) continue;
            var kind = run.Simulation ? $"SIMULATION - NOT A LIVE CALL | {run.Id:N}" : "PAPER";
            var instrument = row.Market == "india" ? "NIFTY 50 IST" : "QQQ ET | 1m bar simulation";
            var at = TimeZoneInfo.ConvertTime(e.At, ExchangeZone(row.Market));
            var label = state.BarOnly && row.Market == "india" ? " | candle approximation" : "";
            var message = FormattableString.Invariant($"**{kind}**\n{instrument} {at:yyyy-MM-dd HH:mm:ss}{label}\n{e.Message}");
            state.Events[i] = e with { Message = message };
            if (frozen is { Length: 0 }) continue;
            var eventId = Guid.NewGuid();
            db.Add(new ScalpMessage(eventId, run.Id, i, run.Simulation));
            await QueuePartsAsync(row, eventId, [message], now, ct, frozen);
        }
    }

    private async Task<TelegramPaperNotification> QueuePartsAsync(PaperPortfolio row, Guid eventId,
        IReadOnlyList<string> messages, DateTimeOffset now, CancellationToken ct, TopicBinding[]? frozen = null)
    {
        var destinations = await (from s in db.Set<PortfolioSubscription>().AsNoTracking()
                                  join d in db.Set<PortfolioDestination>() on s.DestinationId equals d.Id
                                  join b in db.Set<PortfolioBot>() on d.TenantId equals b.TenantId
                                  where s.PortfolioId == row.Id && s.TenantId == row.TenantId && d.TenantId == s.TenantId
                                      && d.Enabled && d.BotVersion == b.Version
                                  select new { Destination = d, s.BindingId }).ToListAsync(ct);
        var ids = new List<Guid>();
        foreach (var route in destinations)
        {
            var d = route.Destination;
            if (frozen != null && !frozen.Contains(new TopicBinding(route.BindingId, d.Id, d.Version, d.BotVersion))) continue;
            for (int i = 0; i < messages.Count; ++i)
            {
                var id = Guid.NewGuid();
                db.Add(new PortfolioNotificationPart
                {
                    Id = id, PortfolioId = row.Id, EventId = eventId, DestinationId = d.Id, BindingId = route.BindingId,
                    ChatId = d.ChatId, ThreadId = d.ThreadId, BotVersion = d.BotVersion, DestinationVersion = d.Version,
                    Part = i, Message = messages[i], At = now
                });
                ids.Add(id);
            }
        }
        return new(ids.Count == 0 ? "disabled" : "pending", false, ids);
    }
}

public sealed class PortfolioNotifications(MarketEdgeDbContext db, TimeProvider clock, IDataProtectionProvider keys,
    ITelegramTopicTestSender sender, ILogger<PortfolioNotifications> log)
{
    public async Task<Guid[]> PendingAsync(CancellationToken ct)
    {
        var parts = db.Set<PortfolioNotificationPart>();
        var expired = clock.GetUtcNow().AddMinutes(-2);
        await parts.Where(p => p.Status == "sending" && p.At < expired)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, "uncertain"), ct);
        await parts.Where(p => p.Status == "pending" && parts.Any(other => other.EventId == p.EventId &&
                other.DestinationId == p.DestinationId && other.Part < p.Part &&
                (other.Status == "failed" || other.Status == "uncertain" || other.Status == "canceled")))
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, "canceled"), ct);
        var messages = db.Set<ScalpMessage>();
        var ordered = from part in parts
                      join m in messages on part.EventId equals m.EventId into linked
                      from m in linked.DefaultIfEmpty()
                      where part.Status == "pending" && !parts.Any(other => other.EventId == part.EventId &&
                          other.DestinationId == part.DestinationId && other.Part < part.Part && other.Status != "sent")
                      where m == null || !(from earlier in messages join p in parts on earlier.EventId equals p.EventId
                          where earlier.RunId == m.RunId && earlier.Sequence < m.Sequence &&
                              p.DestinationId == part.DestinationId && (p.Status == "pending" || p.Status == "sending")
                          select earlier.EventId).Any()
                      orderby m != null && m.Simulation, part.At
                      select part.Id;
        return await ordered.Take(100).ToArrayAsync(ct);
    }

    public async Task DeliverAsync(Guid id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var parts = db.Set<PortfolioNotificationPart>();
        // Commit the one-way sending transition first. A lost Telegram response must not trigger another post.
        if (await parts.Where(p => p.Id == id && p.Status == "pending")
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, "sending").SetProperty(p => p.At, now), ct) != 1) return;
        var part = await parts.SingleAsync(p => p.Id == id, ct);
        var bot = await (from s in db.Set<PortfolioSubscription>()
                         join p in db.Set<PaperPortfolio>() on s.PortfolioId equals p.Id
                         join d in db.Set<PortfolioDestination>() on s.DestinationId equals d.Id
                         join b in db.Set<PortfolioBot>() on d.TenantId equals b.TenantId
                         where !p.Archived && p.TenantId == b.TenantId && p.Id == part.PortfolioId && s.BindingId == part.BindingId
                            && d.Id == part.DestinationId && d.Enabled && d.ChatId == part.ChatId && d.ThreadId == part.ThreadId
                            && d.Version == part.DestinationVersion && b.Version == part.BotVersion && d.BotVersion == b.Version
                         select b).AsNoTracking().SingleOrDefaultAsync(ct);
        if (bot == null) part.Status = "canceled";
        else
        {
            try
            {
                var token = PortfolioProtection.Bot(keys, bot).Unprotect(bot.ProtectedToken);
                await sender.SendFormattedAsync(token, part.ChatId, part.ThreadId,
                    TelegramMessageFormatting.Render(part.Message), ct);
                part.Status = "sent";
            }
            catch (CryptographicException) { part.Status = "failed"; }
            catch (Exception ex) when (ex is PortfolioError or HttpRequestException or OperationCanceledException)
            {
                part.Status = "uncertain";
            }
        }
        part.At = clock.GetUtcNow();
        if (part.Status != "sent")
        {
            log.LogWarning("Telegram part {PartId}: {Status}", part.Id, part.Status);
            db.Add(new PortfolioActivity(Guid.NewGuid(), part.PortfolioId, Guid.Empty, "telegram_delivery",
                $"Telegram delivery {part.Id}: {part.Status}.", part.At));
            await parts.Where(p => p.EventId == part.EventId && p.DestinationId == part.DestinationId && p.Status == "pending")
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, "canceled"), ct);
        }
        await db.SaveChangesAsync(ct);
    }
}
