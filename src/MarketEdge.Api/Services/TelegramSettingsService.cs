using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService(MarketEdgeDbContext db, TimeProvider clock, TelegramTokenCipher cipher)
{
    private static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(2);
    private static PortfolioError Missing() => new(404, "Telegram settings are not available for this identity.");
    private static PortfolioError Changed() => new(409, "Telegram settings changed; refresh and retry.");
    private static PortfolioError Invalid(string message) => new(400, message);
    private static string Number(long id) => id.ToString(CultureInfo.InvariantCulture);

    private IQueryable<PaperPortfolio> Owned(PortfolioActor owner) => db.Set<PaperPortfolio>().AsNoTracking()
        .Where(p => p.TenantId == owner.TenantId && p.OwnerId == owner.PrincipalId && !p.Archived && p.Strategy == "long_swing");
    private IQueryable<TelegramOwnerBot> Bots(PortfolioActor owner) => db.Set<TelegramOwnerBot>()
        .Where(b => b.TenantId == owner.TenantId && b.OwnerId == owner.PrincipalId);
    private IQueryable<TelegramPortfolioTopic> Topics(PortfolioActor owner) => db.Set<TelegramPortfolioTopic>()
        .Where(b => b.TenantId == owner.TenantId && b.OwnerId == owner.PrincipalId);
    private IQueryable<TelegramLinkChallenge> Codes(PortfolioActor owner) => db.Set<TelegramLinkChallenge>()
        .Where(b => b.TenantId == owner.TenantId && b.OwnerId == owner.PrincipalId);

    private Task<TelegramOwnerBot?> LockBotAsync(PortfolioActor owner, CancellationToken ct) => db.Set<TelegramOwnerBot>()
        .FromSqlInterpolated($"""
            SELECT * FROM [portfolio].[TelegramOwnerBots] WITH (UPDLOCK,HOLDLOCK)
            WHERE [TenantId]={owner.TenantId} AND [OwnerId]={owner.PrincipalId}
            """).SingleOrDefaultAsync(ct);

    private static TelegramSettingsView View(Guid id, TelegramOwnerBot? bot, TelegramPortfolioTopic? topic) => new(id, bot != null,
        bot == null ? null : Number(bot.BotUserId), bot?.LinkedSenderId != null, bot?.LinkedSenderId is long sender ? Number(sender) : null,
        topic?.ChatId is long chat ? Number(chat) : null, topic?.MessageThreadId, bot?.BotVersion ?? 0, topic?.RouteVersion ?? 0,
        topic?.Enabled ?? false, topic?.NotifyPlans ?? false, topic?.NotifyTrades ?? false, bot?.HeartbeatAt);

    public async Task<TelegramSettingsView> GetAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        return View(id, await Bots(owner).AsNoTracking().SingleOrDefaultAsync(ct),
            await Topics(owner).AsNoTracking().SingleOrDefaultAsync(t => t.PortfolioId == id, ct));
    }

    private static long TokenId(string token)
    {
        var sep = token.IndexOf(':');
        if (sep is < 1 or > 16 || !long.TryParse(token.AsSpan(0, sep), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id <= 0 || !token.AsSpan(0, sep).SequenceEqual(Number(id)) || token.Length - sep - 1 is < 20 or > 128
            || !token[(sep + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw Invalid("Invalid Telegram bot token format.");
        return id;
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        { throw new PortfolioError(409, "That bot or topic is already bound."); }
    }

    private async Task ClearBindingsAsync(PortfolioActor owner, TelegramOwnerBot bot, CancellationToken ct)
    {
        bot.BotVersion = checked(bot.BotVersion + 1);
        bot.ListenerId = null;
        bot.HeartbeatAt = null;
        bot.GroupId = null;
        bot.LinkedSenderId = null;
        foreach (var t in await Topics(owner).ToListAsync(ct))
        {
            t.RouteVersion = checked(t.RouteVersion + 1);
            t.Enabled = false;
            t.ChatId = null;
            t.MessageThreadId = null;
        }
        await Codes(owner).ExecuteDeleteAsync(ct);
    }

    public async Task<TelegramSettingsView> PutAsync(PortfolioActor owner, Guid id, TelegramSettingsWrite request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await LockBotAsync(owner, ct);
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        var topic = await Topics(owner).SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
        if (request.BotVersion != (bot?.BotVersion ?? 0) || request.RouteVersion != (topic?.RouteVersion ?? 0)) throw Changed();
        if (request.BotToken is { } token)
        {
            var botId = TokenId(token);
            if (request.Enabled) throw Invalid("Verify the new bot and topic before enabling delivery.");
            if (bot is null)
            {
                bot = new() { TenantId = owner.TenantId, OwnerId = owner.PrincipalId, IntegrationId = Guid.NewGuid(), Ciphertext = [] };
                db.Add(bot);
            }
            if (bot.BotUserId != botId) { bot.NextOffset = 0; bot.OffsetAdvancedAt = null; }
            await ClearBindingsAsync(owner, bot, ct);
            bot.BotUserId = botId;
            bot.Ciphertext = cipher.Protect(bot, token);
        }
        if (bot is null) throw new PortfolioError(409, "Set up the Telegram bot first.");
        if (topic is null)
        {
            topic = new() { PortfolioId = id, TenantId = owner.TenantId, OwnerId = owner.PrincipalId };
            db.Add(topic);
        }
        if (request.Enabled && (bot.LinkedSenderId is null || topic.ChatId is null || topic.ChatId != bot.GroupId || topic.MessageThreadId is not > 1))
            throw new PortfolioError(409, "Link the owner and verify this portfolio's forum topic first.");
        topic.RouteVersion = checked(topic.RouteVersion + 1);
        topic.Enabled = request.Enabled;
        topic.NotifyPlans = request.NotifyPlans;
        topic.NotifyTrades = request.NotifyTrades;
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
        return View(id, bot, topic);
    }

    private static string HashCode(string code) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code)));

    public async Task<object> ChallengeAsync(PortfolioActor owner, Guid id, TelegramChallengeRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var bot = await LockBotAsync(owner, ct);
        if (!await Owned(owner).AnyAsync(p => p.Id == id, ct)) throw Missing();
        if (request.Kind is not ("owner" or "topic")) throw Invalid("Unknown Telegram challenge kind.");
        if (bot is null) throw new PortfolioError(409, "Set up the Telegram bot first.");
        var topic = await Topics(owner).AsNoTracking().SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
        var revision = topic?.RouteVersion ?? 0;
        if (request.BotVersion != bot.BotVersion || request.RouteVersion != revision) throw Changed();
        if (request.Kind == "topic" && bot.LinkedSenderId == null) throw new PortfolioError(409, "Link the owner in a private bot chat first.");
        var now = clock.GetUtcNow();
        await Codes(owner).Where(c => c.ExpiresAt <= now || c.Kind == request.Kind &&
            (request.Kind == "owner" || c.PortfolioId == id)).ExecuteDeleteAsync(ct);
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var expiresAt = now.AddMinutes(10);
        db.Add(new TelegramLinkChallenge(HashCode(code), owner.TenantId, owner.PrincipalId, id, request.Kind, bot.BotVersion, revision, expiresAt));
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
        return new { request.Kind, Code = code, ExpiresAt = expiresAt };
    }

    public async Task<TelegramAgentSettings> AgentSettingsAsync(PortfolioActor planner, Guid id, CancellationToken ct)
    {
        var p = await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && p.TenantId == planner.TenantId
            && !p.Archived && p.Strategy == "long_swing" && db.Set<PortfolioGrant>().Any(g => g.PortfolioId == id
                && g.PrincipalId == planner.PrincipalId && g.CanPlan), ct) ?? throw Missing();
        var topic = await Topics(new(p.TenantId, p.OwnerId)).AsNoTracking().SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
        var enabled = topic?.Enabled == true;
        return new(id, p.Market, p.Market + "_swing", enabled, topic?.RouteVersion ?? 0,
            enabled ? topic!.ChatId : null, enabled ? topic!.MessageThreadId : null);
    }
}
