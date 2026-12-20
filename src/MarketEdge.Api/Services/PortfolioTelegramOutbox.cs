using System.Globalization;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

internal sealed record TelegramOutboxLease(TelegramSettingsService Settings, PortfolioActor Owner, Guid ListenerId, int BotVersion)
{
    internal async Task<Guid> RequireAsync(CancellationToken ct) =>
        (await Settings.RequireLeaseAsync(Owner, ListenerId, BotVersion, ct)).IntegrationId;
}

public sealed partial class PortfolioService
{
    internal sealed record OutboxDestination(Guid IntegrationId, int BotVersion, int BindingVersion, long ChatId, int ThreadId);
    private const int DeliveryAttemptLimit = 8;

    internal Task<OutboxDestination?> TelegramDestinationAsync(Guid portfolioId, string kind, CancellationToken ct) =>
        (from t in db.Set<TelegramPortfolioTopic>().AsNoTracking()
         join b in db.Set<TelegramOwnerBot>() on new { t.TenantId, t.OwnerId } equals new { b.TenantId, b.OwnerId }
         join p in db.Set<PaperPortfolio>() on new { t.TenantId, t.OwnerId, Id = t.PortfolioId } equals new { p.TenantId, p.OwnerId, p.Id }
         where t.PortfolioId == portfolioId && !p.Archived && p.Strategy == "long_swing"
             && t.Enabled && t.RouteVersion > 0 && b.BotVersion > 0 && b.LinkedSenderId > 0
             && t.ChatId < 0 && t.MessageThreadId > 1 && t.ChatId == b.GroupId
             && (kind == "test" || (kind == "swing" ? t.NotifyTrades : t.NotifyPlans))
         select new OutboxDestination(b.IntegrationId, b.BotVersion, t.RouteVersion, t.ChatId!.Value, t.MessageThreadId!.Value))
        .SingleOrDefaultAsync(ct);

    private static string Tickers(IEnumerable<string> tickers)
    {
        var symbols = tickers.Where(ValidTicker).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return symbols.Length == 0 ? "none" : string.Join(", ", symbols.Take(8)) +
            (symbols.Length > 8 ? $" (+{symbols.Length - 8} more)" : "");
    }

    private async Task EnqueueTelegramPlanAsync(PaperPortfolio row, PortfolioPlan plan, IReadOnlyCollection<string> added,
        DateTimeOffset now, CancellationToken ct)
    {
        var route = await TelegramDestinationAsync(row.Id, "plan", ct);
        if (route is null) return;
        var retained = await db.Set<PortfolioWatchItem>().CountAsync(w => w.PortfolioId == row.Id
            && w.Status == "active" && w.PlanId != plan.Id, ct);
        AddDelivery(row, route, "plan", plan.Id, now,
            $"Published watchlist for {plan.TargetSession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}. Added: {Tickers(added)}. Retained: {retained}.");
    }

    private async Task EnqueueTelegramAddedAsync(PaperPortfolio row, Guid requestId, IReadOnlyCollection<string> tickers,
        DateTimeOffset now, CancellationToken ct)
    {
        if (tickers.Count == 0) return;
        if (await TelegramDestinationAsync(row.Id, "addition", ct) is { } route)
            AddDelivery(row, route, "addition", requestId, now, $"Approved watchlist addition. Added: {Tickers(tickers)}. Other waiting setups retained.");
    }

    private async Task<TelegramPaperNotification> EnqueueTelegramSwingAsync(PaperPortfolio row, SwingRunResult result,
        DateTimeOffset now, CancellationToken ct, bool worker = false)
    {
        var hasAction = result.Actions.Any(a => a.Kind is "entry" or "exit" or "stop_move");
        var atFinalCandle = result.WindowStart is { } window
            && window >= await Openings(row, now).Where(s => s.Date == result.Session)
                .Select(s => s.Close).SingleAsync(ct);
        if (!hasAction && !atFinalCandle) return new("deferred", false, []);
        var route = worker ? null : await TelegramDestinationAsync(row.Id, "swing", ct);
        if (!worker && route == null) return new("disabled", false, []);
        // New fills, cash entries and stop changes are still pending in this same transaction.
        await db.SaveChangesAsync(ct);
        string text;
        if (hasAction)
        {
            var affected = result.Actions.Where(a => a.PositionId.HasValue).Select(a => a.PositionId!.Value).Distinct().ToArray();
            var positions = await Positions(row).AsNoTracking()
                .Where(p => p.Status == "open" || affected.Contains(p.Id)).ToArrayAsync(ct);
            text = TelegramPortfolioMessages.PaperRun(row, result, positions, await CashAsync(row, ct));
        }
        else
        {
            var earlierChecks = await db.Set<PortfolioTick>().CountAsync(t => t.PortfolioId == row.Id
                && t.Session == result.Session && t.WindowStart != null && t.WindowStart < result.WindowStart, ct);
            text = TelegramPortfolioMessages.PaperDailyDigest(row, result, earlierChecks + 1);
        }
        var prefix = $"**[{(row.Market == "india" ? "India" : "US")} Swing]**\n\n";
        var parts = TelegramPortfolioMessages.Split(text, TelegramPortfolioMessages.OutboxLimit - prefix.Length,
            FormattableString.Invariant($"**Paper Swing {result.Session:yyyy-MM-dd}** | run {result.RunId:D}"));
        if (worker) return await QueuePartsAsync(row, result.RunId, parts.Select(p => prefix + p).ToArray(), now, ct);
        var deliveries = new List<Guid>();
        for (var i = 0; i < parts.Count; i++)
        {
            var receipt = i == 0 ? result.RunId :
                new Guid(Convert.FromHexString(Digest(FormattableString.Invariant($"telegram-swing-part/v1:{result.RunId:D}:{i}")))[..16]);
            var delivery = AddDelivery(row, route!, "swing", receipt, now, parts[i]);
            delivery.AvailableAt = now.AddMilliseconds(i);
            deliveries.Add(delivery.Id);
        }
        return new("pending", false, deliveries);
    }

    private TelegramDelivery AddDelivery(PaperPortfolio row, OutboxDestination route, string kind, Guid receipt,
        DateTimeOffset now, string message)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Delivery requires a transaction.");
        var delivery = new TelegramDelivery
        {
            Id = Guid.NewGuid(), PortfolioId = row.Id, IntegrationId = route.IntegrationId, Kind = kind, ReceiptId = receipt,
            BotVersion = route.BotVersion, BindingVersion = route.BindingVersion, ChatId = route.ChatId, ThreadId = route.ThreadId,
            CreatedAt = now, AvailableAt = now, Message = kind == "swing"
                ? $"**[{(row.Market == "india" ? "India" : "US")} Swing]**\n\n{message}"
                : $"[{(row.Market == "india" ? "India" : "US")} Swing] {message}"
        };
        db.Add(delivery);
        return delivery;
    }

    public Task<TelegramTestReceipt> QueueTelegramTestAsync(PortfolioActor owner, Guid id, TelegramTestRequest request, CancellationToken ct) =>
        MutateAsync<TelegramTestReceipt>(owner, id, null, async (row, now) =>
        {
            if (request.RequestId == Guid.Empty) throw Invalid("Test request ID is required.");
            var old = await db.Set<TelegramDelivery>().AsNoTracking()
                .SingleOrDefaultAsync(d => d.PortfolioId == id && d.Kind == "test" && d.ReceiptId == request.RequestId, ct);
            if (old != null) return new(old.Id, old.Status);
            var route = await TelegramDestinationAsync(id, "test", ct) ?? throw Conflict("No enabled verified Telegram topic.");
            var added = AddDelivery(row, route, "test", request.RequestId, now, "Test notification from MarketEdge.");
            return new(added.Id, added.Status);
        }, ct);

    public async Task<TelegramDeliverySummary> TelegramDeliverySummaryAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        var now = clock.GetUtcNow();
        return await db.Set<TelegramDelivery>().Where(d => d.PortfolioId == id).GroupBy(d => d.PortfolioId)
            .Select(g => new TelegramDeliverySummary(
                g.Count(d => d.Status == "pending" || d.Status == "claimed" || d.Status == "sending" && d.LeaseUntil > now),
                g.Count(d => d.Status == "failed"),
                g.Count(d => d.Status == "uncertain" || d.Status == "sending" && d.LeaseUntil <= now),
                g.Max(d => d.SentAt))).SingleOrDefaultAsync(ct) ?? new(0, 0, 0, null);
    }

    internal async Task<TelegramDeliveryClaim?> ClaimTelegramDeliveryAsync(TelegramOutboxLease lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var integrationId = await lease.RequireAsync(ct);
        await db.Set<TelegramDelivery>().Where(d => d.IntegrationId == integrationId && d.Status == "sending" && d.LeaseUntil <= now)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, "uncertain").SetProperty(d => d.LeaseUntil, (DateTimeOffset?)null), ct);
        // A claim discloses no content/destination and can safely be recovered if the worker dies before begin.
        var item = await db.Set<TelegramDelivery>().FromSqlInterpolated($"""
            SELECT TOP (1) * FROM [portfolio].[TelegramOutbox] WITH (UPDLOCK, ROWLOCK)
            WHERE [IntegrationId]={integrationId} AND (([Status]='pending' AND [AvailableAt]<={now})
                OR ([Status]='claimed' AND [LeaseUntil]<={now}))
            ORDER BY [AvailableAt], [CreatedAt], [Id]
            """).AsTracking().FirstOrDefaultAsync(ct);
        TelegramDeliveryClaim? result = null;
        if (item != null)
        {
            item.Status = "claimed";
            item.LeaseUntil = now.AddMinutes(2);
            item.LeaseId = Guid.NewGuid();
            result = new(item.Id, item.LeaseId.Value);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return result;
    }

    internal async Task<TelegramDelivery> LockDeliveryAsync(Guid integrationId, Guid id, Guid lease, CancellationToken ct)
    {
        var delivery = await db.Set<TelegramDelivery>().FromSqlInterpolated($"""
            SELECT * FROM [portfolio].[TelegramOutbox] WITH (UPDLOCK, ROWLOCK)
            WHERE [IntegrationId]={integrationId} AND [Id]={id} AND [LeaseId]={lease}
            """).AsTracking().SingleOrDefaultAsync(ct);
        return delivery ?? throw Missing();
    }

    internal async Task<TelegramDeliverySend?> BeginTelegramDeliveryAsync(TelegramOutboxLease lease, Guid id,
        TelegramDeliveryBegin request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var integrationId = await lease.RequireAsync(ct);
        var d = await LockDeliveryAsync(integrationId, id, request.LeaseId, ct);
        var now = clock.GetUtcNow();
        if (d.Status != "claimed" || d.LeaseUntil <= now) throw Conflict("Delivery lease is not available.");
        var route = await TelegramDestinationAsync(d.PortfolioId, d.Kind, ct);
        TelegramDeliverySend? send = null;
        if (route != new OutboxDestination(d.IntegrationId, d.BotVersion, d.BindingVersion, d.ChatId, d.ThreadId))
        {
            d.Status = "canceled";
            d.LeaseUntil = null;
        }
        else
        {
            // From this commit on the external send could have happened. Never reclaim this state as pending.
            d.Status = "sending";
            d.Attempts++;
            d.LeaseUntil = now.AddMinutes(2);
            var formatted = TelegramMessageFormatting.Render(d.Message);
            send = new(d.ChatId, d.ThreadId, formatted.Text, d.BotVersion, d.PortfolioId, d.BindingVersion, formatted.Entities);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return send;
    }

    internal async Task AckTelegramDeliveryAsync(TelegramOutboxLease lease, Guid id, TelegramDeliveryAck request, CancellationToken ct)
    {
        if (request.Outcome is not ("sent" or "failed" or "uncertain" or "retry")
            || request.RetryAfterSeconds is < 0 || request.Outcome != "retry" && request.RetryAfterSeconds != null)
            throw Invalid("Invalid delivery outcome.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var integrationId = await lease.RequireAsync(ct);
        var d = await LockDeliveryAsync(integrationId, id, request.LeaseId, ct);
        var status = request.Outcome == "retry" ? d.Attempts >= DeliveryAttemptLimit ? "failed" : "pending" : request.Outcome;
        if (d.Status != "sending")
        {
            if (d.Status == status) return; // lost acknowledgement reply; no second state change.
            throw Conflict("Delivery cannot accept this acknowledgement.");
        }
        var now = clock.GetUtcNow();
        if (d.LeaseUntil <= now)
        {
            d.Status = "uncertain";
            d.LeaseUntil = null;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (request.Outcome == "uncertain") return;
            throw Conflict("Delivery expired after send clearance.");
        }
        d.Status = status;
        d.LeaseUntil = null;
        if (status == "sent") d.SentAt = now;
        if (status == "pending") d.AvailableAt = now.AddSeconds(Math.Max(1 << d.Attempts, request.RetryAfterSeconds ?? 0));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
