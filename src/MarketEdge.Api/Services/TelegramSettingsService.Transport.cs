using System.Globalization;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService
{
    private static bool Current(TelegramOwnerBot bot, Guid listenerId, int version, DateTimeOffset now) =>
        listenerId != Guid.Empty && bot.ListenerId == listenerId && bot.BotVersion == version
        && bot.HeartbeatAt is { } at && at <= now && now < at + LeaseLifetime;

    private static PortfolioError NoLease() => new(409, "Telegram listener lease or credential version is no longer current.");

    // Outbox callers use the same check under their transaction before releasing destination or content.
    public async Task<TelegramOwnerBot> RequireLeaseAsync(PortfolioActor owner, Guid listenerId, int botVersion, CancellationToken ct)
    {
        var bot = db.Database.CurrentTransaction is null ? await Bots(owner).AsNoTracking().SingleOrDefaultAsync(ct)
            : await LockBotAsync(owner, ct);
        if (bot == null || !Current(bot, listenerId, botVersion, clock.GetUtcNow())) throw NoLease();
        return bot;
    }

    private async Task<TelegramTransportState> StateAsync(PortfolioActor owner, TelegramOwnerBot bot, CancellationToken ct)
    {
        var rows = await (from topic in Topics(owner).AsNoTracking()
            join p in Owned(owner) on topic.PortfolioId equals p.Id
            where topic.Enabled && topic.ChatId != null && topic.ChatId == bot.GroupId && bot.LinkedSenderId != null
            orderby topic.PortfolioId
            select new { p.Id, p.Market, topic.RouteVersion, topic.ChatId, topic.MessageThreadId }).Take(101).ToListAsync(ct);
        if (rows.Count > 100) throw new PortfolioError(409, "Too many enabled topics for this listener.");
        return new(Number(bot.BotUserId), bot.BotVersion, bot.LinkedSenderId is long sender ? Number(sender) : null, bot.NextOffset,
            rows.Select(t => new TelegramTransportRoute(t.Id, t.Market, true, bot.BotVersion, t.RouteVersion, Number(t.ChatId!.Value), t.MessageThreadId)).ToArray());
    }

    public async Task<TelegramTransportState> SessionAsync(PortfolioActor owner, TelegramSessionRequest request, CancellationToken ct)
    {
        if (request.ListenerId == Guid.Empty) throw Invalid("Listener identity is required.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await LockBotAsync(owner, ct) ?? throw Missing();
        var now = clock.GetUtcNow();
        if (bot.ListenerId is { } other && other != request.ListenerId && bot.HeartbeatAt is { } last && now < last + LeaseLifetime)
            throw NoLease();
        ResetOldOffset(bot, now);
        bot.ListenerId = request.ListenerId;
        bot.HeartbeatAt = now;
        var response = (await StateAsync(owner, bot, ct)) with { Token = cipher.Unprotect(bot) };
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
        return response;
    }

    private static bool ResetOldOffset(TelegramOwnerBot bot, DateTimeOffset now)
    {
        // Telegram may randomize update_id after a week without updates.
        if (bot.OffsetAdvancedAt is { } advanced && now >= advanced.AddDays(7))
        {
            bot.NextOffset = 0;
            bot.OffsetAdvancedAt = null;
            return true;
        }
        return false;
    }

    public async Task<TelegramTransportState> HeartbeatAsync(PortfolioActor owner, TelegramHeartbeatRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await RequireLeaseAsync(owner, request.ListenerId, request.BotVersion, ct);
        var now = clock.GetUtcNow();
        var reset = ResetOldOffset(bot, now);
        if (request.NextOffset is { } offset)
        {
            if (offset < 0 || offset > 1L + int.MaxValue) throw Invalid("Invalid Telegram update offset.");
            if (offset < bot.NextOffset) throw Changed();
            if (!reset && offset > bot.NextOffset) { bot.NextOffset = offset; bot.OffsetAdvancedAt = now; }
        }
        bot.HeartbeatAt = now;
        await SaveAsync(ct);
        var response = await StateAsync(owner, bot, ct);
        await tx.CommitAsync(ct);
        return response;
    }

    private static bool Id(string? text, out long value) => long.TryParse(text, NumberStyles.AllowLeadingSign,
        CultureInfo.InvariantCulture, out value) && Number(value) == text && value is not 0 && value is >= -4503599627370495L and <= 4503599627370495L;

    public async Task VerifyAsync(PortfolioActor owner, TelegramVerifyRequest request, CancellationToken ct)
    {
        if (request.Code is not { Length: 40 } || !request.Code.All(char.IsAsciiHexDigit)
            || !Id(request.SenderId, out var sender) || sender <= 0 || !Id(request.ChatId, out var chat))
            throw Invalid("Invalid Telegram verification message.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await RequireLeaseAsync(owner, request.ListenerId, request.BotVersion, ct);
        var digest = HashCode(request.Code);
        var challenge = await Codes(owner).AsNoTracking().SingleOrDefaultAsync(c => c.Digest == digest, ct);
        if (challenge == null || challenge.ExpiresAt <= clock.GetUtcNow() || challenge.BotVersion != bot.BotVersion
            || !await Owned(owner).AnyAsync(p => p.Id == challenge.PortfolioId, ct)) throw Changed();
        var topic = await Topics(owner).SingleOrDefaultAsync(t => t.PortfolioId == challenge.PortfolioId, ct);
        if ((topic?.RouteVersion ?? 0) != challenge.RouteVersion) throw Changed();
        if (challenge.Kind == "owner")
        {
            if (request.ChatType != "private" || request.IsForum || request.MessageThreadId != null || chat != sender)
                throw Invalid("Use the bot's private chat to link an owner.");
            await ClearBindingsAsync(owner, bot, ct);
            bot.LinkedSenderId = sender;
        }
        else
        {
            if (request.ChatType != "supergroup" || !request.IsForum || request.MessageThreadId is not > 1 || chat >= 0
                || bot.LinkedSenderId != sender || (bot.GroupId.HasValue && bot.GroupId != chat))
                throw new PortfolioError(403, "Use a separate forum topic in the linked owner's group.");
            if (topic == null)
            {
                topic = new() { PortfolioId = challenge.PortfolioId, TenantId = owner.TenantId, OwnerId = owner.PrincipalId };
                db.Add(topic);
            }
            bot.GroupId = chat;
            topic.ChatId = chat;
            topic.MessageThreadId = request.MessageThreadId;
            topic.Enabled = false;
            topic.RouteVersion = checked(topic.RouteVersion + 1);
            await Codes(owner).Where(c => c.Digest == digest).ExecuteDeleteAsync(ct);
        }
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
    }
}
