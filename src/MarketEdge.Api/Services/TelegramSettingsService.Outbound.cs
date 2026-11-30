using System.Security.Cryptography;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService
{
    private static string OutboundDigest(Guid id, TelegramOutboundTopic d, string receipt) =>
        HashCode(FormattableString.Invariant($"outbound-test-v1:{id:D}:{d.BotVersion}:{d.RouteVersion}:{d.ChatId}:{d.MessageThreadId}:{receipt}"));

    // Only the owner calls this after taking the shared bot lock. Never reinterpret an inbound route.
    private async Task<(TelegramOwnerBot Bot, TelegramPortfolioTopic? Topic, long Chat)> OutboundBinding(
        PortfolioActor owner, Guid id, TelegramOutboundTopic d, CancellationToken ct)
    {
        if (!Id(d.ChatId, out var chat) || !d.ChatId.StartsWith("-100", StringComparison.Ordinal)
            || d.ChatId.Length < 5 || d.ChatId[4] == '0' || d.MessageThreadId <= 1)
            throw Invalid("Use the numeric ID of a private forum supergroup and a non-General topic.");
        var bot = await LockBotAsync(owner, ct);
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        if (bot is null) throw new PortfolioError(409, "Save the bot token first.");
        var topic = await Topics(owner).SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
        if (d.BotVersion != bot.BotVersion || d.RouteVersion != (topic?.RouteVersion ?? 0)) throw Changed();
        if (bot.LinkedSenderId != null || topic?.Enabled == true)
            throw new PortfolioError(409, "This bot uses linked inbound topics. Manage these in the inbound settings.");
        if (await db.Set<TelegramPortfolioTopic>().AnyAsync(t => t.PortfolioId != id && t.ChatId == chat
                && t.MessageThreadId == d.MessageThreadId, ct))
            throw new PortfolioError(409, "That topic already belongs to another portfolio.");
        return (bot, topic, chat);
    }

    public async Task<TelegramTopicTestResult> TestOutboundAsync(PortfolioActor owner, Guid id, TelegramOutboundTopic d,
        ITelegramTopicTestSender sender, CancellationToken ct)
    {
        var receipt = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(10);
        string token;
        long chat;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var binding = await OutboundBinding(owner, id, d, ct);
            chat = binding.Chat;
            var pending = Codes(owner).Where(c => c.Kind == "topic" && c.PortfolioId == id);
            if (await pending.AnyAsync(c => c.ExpiresAt > expires.AddSeconds(-30), ct))
                throw new PortfolioError(429, "Wait 30 seconds before sending another test.");
            await pending.ExecuteDeleteAsync(ct);
            // Share the single pending topic slot; the domain-separated digest cannot redeem an inbound /bind.
            db.Add(new TelegramLinkChallenge(OutboundDigest(id, d, receipt), owner.TenantId, owner.PrincipalId, id,
                "topic", d.BotVersion, d.RouteVersion, expires));
            token = cipher.Unprotect(binding.Bot);
            await SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
        await sender.TestAsync(token, chat, d.MessageThreadId, ct);
        return new(receipt, expires);
    }

    public async Task ConfirmOutboundAsync(PortfolioActor owner, Guid id, TelegramOutboundSave request, CancellationToken ct)
    {
        if (request.Receipt is not { Length: 48 } || !request.Receipt.All(char.IsAsciiHexDigit))
            throw Invalid("A successful topic test is required.");
        var d = request.Destination;
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (_, topic, chat) = await OutboundBinding(owner, id, d, ct);
        var digest = OutboundDigest(id, d, request.Receipt);
        var consumed = await Codes(owner).Where(c => c.PortfolioId == id && c.Kind == "topic" && c.Digest == digest
            && c.BotVersion == d.BotVersion && c.RouteVersion == d.RouteVersion && c.ExpiresAt > now).ExecuteDeleteAsync(ct);
        if (consumed != 1) throw Changed();
        if (topic == null)
        {
            topic = new() { TenantId = owner.TenantId, OwnerId = owner.PrincipalId, PortfolioId = id };
            db.Add(topic);
        }
        topic.ChatId = chat;
        topic.MessageThreadId = d.MessageThreadId;
        topic.RouteVersion = checked(topic.RouteVersion + 1);
        // Do not link a Telegram sender or enable inbox processing or scheduled notifications.
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task ClearOutboundAsync(PortfolioActor owner, Guid id, TelegramTopicVersions v, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await LockBotAsync(owner, ct);
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        var topic = await Topics(owner).SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
        if (bot is null || topic is null || bot.LinkedSenderId != null || topic.Enabled ||
            bot.BotVersion != v.BotVersion || topic.RouteVersion != v.RouteVersion) throw Changed();
        topic.ChatId = null;
        topic.MessageThreadId = null;
        topic.RouteVersion = checked(topic.RouteVersion + 1);
        await Codes(owner).Where(c => c.Kind == "topic" && c.PortfolioId == id).ExecuteDeleteAsync(ct);
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
    }
}
