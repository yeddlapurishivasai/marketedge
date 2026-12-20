using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Controllers;

public sealed record CatalogModel(Guid Id, int Version, string Name, string Endpoint, string Deployment,
    decimal InputRate, decimal OutputRate, int ContextTokens, int OutputTokens, bool Enabled, bool KeyConfigured, string? BaseModel)
{
    public bool Supported => PortfolioFoundryEndpoint.SupportedModel(BaseModel ?? Deployment);
}
public sealed record CatalogDestination(Guid Id, int Version, string Name, string ChatId, int MessageThreadId,
    int BotVersion, bool Enabled);
public sealed record PortfolioCatalog(CatalogModel[] Models, bool BotConfigured, int BotVersion, CatalogDestination[] Destinations);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogModelWrite(Guid? Id, int Version, string Name, string Endpoint, string Deployment,
    decimal InputRate, decimal OutputRate, int ContextTokens, int OutputTokens, bool Enabled, string? ApiKey = null,
    string? BaseModel = null)
{
    public override string ToString() => nameof(CatalogModelWrite);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogBotWrite(int Version, string Token)
{
    public override string ToString() => nameof(CatalogBotWrite);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogTopic(Guid? Id, int Version, string Name, string ChatId, int MessageThreadId, int BotVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogTopicSave(CatalogTopic Destination, string Receipt)
{
    public override string ToString() => nameof(CatalogTopicSave);
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogTopicDisable(int Version);

[ApiController]
[Route("api/portfolios/catalog")]
[ServiceFilter(typeof(PortfolioExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(8192)]
public sealed class PortfolioCatalogController(MarketEdgeDbContext db, TimeProvider clock, AuthOptions auth,
    IConfiguration config, IDataProtectionProvider protection, ITelegramTopicTestSender sender) : ControllerBase
{
    private PortfolioActor Caller()
    {
        PortfolioIdentity.RequireFeature(config);
        if (!auth.Enabled || User.Identity?.IsAuthenticated != true)
            throw new PortfolioError(401, "Sign in to manage shared settings.");
        var actor = PortfolioIdentity.Actor(User);
        if (!Guid.TryParse(auth.TenantId, out var tenant) || actor.TenantId != tenant || User.HasClaim("idtyp", "app")
            || !auth.ScopeList.Any(scope => PortfolioIdentity.HasScope(User, scope)))
            throw new PortfolioError(403, "Delegated access in the configured tenant is required.");
        return actor;
    }

    private static PortfolioError Changed() => new(409, "Shared settings changed or the entry already exists. Refresh and retry.");
    private static PortfolioError InvalidTest() => new(400, "Send a new test and confirm delivery to the intended topic.");
    private static PortfolioError KeyUnavailable() => new(503, "The shared credential could not be accessed.");

    private static string Label(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 120 && !value.Any(char.IsControl)
            ? value.Trim() : throw new PortfolioError(400, "A name of up to 120 characters is required.");

    private static bool ValidRate(decimal value) =>
        value is > 0 and < 1_000_000_000_000m && decimal.Round(value, 6) == value;

    private async Task<IActionResult> Save(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 }) { throw Changed(); }
        return NoContent();
    }

    [HttpGet]
    public async Task<PortfolioCatalog> Get(CancellationToken ct)
    {
        var tenant = Caller().TenantId;
        var models = await db.Set<PortfolioModel>().AsNoTracking().Where(m => m.TenantId == tenant)
            .OrderBy(m => m.Name).Select(m => new CatalogModel(m.Id, m.Version, m.Name, m.Endpoint, m.Deployment,
                m.InputRate, m.OutputRate, m.ContextTokens, m.OutputTokens, m.Enabled, m.ProtectedKey != "", m.BaseModel)).ToArrayAsync(ct);
        var botVersion = await db.Set<PortfolioBot>().Where(b => b.TenantId == tenant)
            .Select(b => b.Version).SingleOrDefaultAsync(ct);
        var topics = await db.Set<PortfolioDestination>().AsNoTracking().Where(d => d.TenantId == tenant)
            .OrderBy(d => d.Name).ThenBy(d => d.ChatId).ThenBy(d => d.ThreadId)
            .ToArrayAsync(ct);
        var destinations = topics.Select(d => new CatalogDestination(d.Id, d.Version, d.Name,
            d.ChatId.ToString(CultureInfo.InvariantCulture), d.ThreadId, d.BotVersion,
            d.Enabled && botVersion > 0 && d.BotVersion == botVersion)).ToArray();
        return new(models, botVersion > 0, botVersion, destinations);
    }

    [HttpGet("telegram-identity")]
    public async Task<TelegramIdentity> TelegramIdentity([FromServices] TelegramIdentityReader reader, CancellationToken ct)
    {
        var tenant = Caller().TenantId;
        var bot = await db.Set<PortfolioBot>().AsNoTracking().SingleOrDefaultAsync(b => b.TenantId == tenant, ct)
            ?? throw Changed();
        var chats = await db.Set<PortfolioDestination>().Where(d => d.TenantId == tenant && d.BotVersion == bot.Version)
            .Select(d => d.ChatId).Distinct().ToArrayAsync(ct);
        string token;
        try { token = PortfolioProtection.Bot(protection, bot).Unprotect(bot.ProtectedToken); }
        catch (CryptographicException) { throw KeyUnavailable(); }
        return await reader.ReadAsync(token, bot.Version, chats, ct);
    }

    [HttpPut("models")]
    public async Task<IActionResult> SaveModel(CatalogModelWrite request, CancellationToken ct)
    {
        var tenant = Caller().TenantId;
        var name = Label(request.Name);
        if (!PortfolioFoundryEndpoint.IsValid(request.Endpoint)
            || request.Deployment is not { Length: > 0 and <= 120 }
            || !request.Deployment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new PortfolioError(400, "Use an Azure Foundry HTTPS v1 Responses endpoint and a valid deployment.");
        if (!PortfolioFoundryEndpoint.SupportedModel(request.BaseModel ?? request.Deployment))
            throw new PortfolioError(422, "Unsupported base model. For a deployment alias, specify the underlying model ID.");
        if (!ValidRate(request.InputRate) || !ValidRate(request.OutputRate)
            || request.OutputTokens < 16 || request.ContextTokens <= request.OutputTokens)
            throw new PortfolioError(400, "Use positive rates with up to six decimals and at least 16 output tokens below context capacity.");

        var models = db.Set<PortfolioModel>().Where(m => m.TenantId == tenant);
        var model = request.Id is Guid id
            ? await models.SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw Changed()
            : new PortfolioModel { Id = Guid.NewGuid(), TenantId = tenant };
        if (model.Version != request.Version
            || await models.AnyAsync(m => m.Id != model.Id && m.Name.ToUpper() == name.ToUpper(), ct))
            throw Changed();

        if (string.IsNullOrEmpty(request.ApiKey))
        {
            if (model.Endpoint != request.Endpoint || string.IsNullOrEmpty(model.ProtectedKey))
                throw new PortfolioError(400, "Supply a new API key for this endpoint.");
        }
        else
        {
            if (request.ApiKey.Length > 1024 || request.ApiKey.Any(c => c is < '!' or > '~'))
                throw new PortfolioError(400, "Supply a valid API key.");
            model.Endpoint = request.Endpoint;
            try { model.ProtectedKey = PortfolioProtection.Model(protection, model).Protect(request.ApiKey); }
            catch (CryptographicException) { throw KeyUnavailable(); }
        }
        model.Name = name;
        model.Deployment = request.Deployment;
        model.BaseModel = request.BaseModel;
        model.InputRate = request.InputRate;
        model.OutputRate = request.OutputRate;
        model.ContextTokens = request.ContextTokens;
        model.OutputTokens = request.OutputTokens;
        model.Enabled = request.Enabled;
        model.Version = checked(model.Version + 1);
        if (request.Id is null) db.Add(model);
        return await Save(ct);
    }

    [HttpPut("bot")]
    public async Task<IActionResult> SaveBot(CatalogBotWrite request, CancellationToken ct)
    {
        var tenant = Caller().TenantId;
        if (request.Token is null || !Regex.IsMatch(request.Token, @"\A[1-9][0-9]{0,15}:[A-Za-z0-9_-]{20,128}\z"))
            throw new PortfolioError(400, "Supply a valid Telegram bot token.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var bot = await db.Set<PortfolioBot>().SingleOrDefaultAsync(b => b.TenantId == tenant, ct);
        if ((bot?.Version ?? 0) != request.Version) throw Changed();
        if (bot is null)
        {
            bot = new PortfolioBot { TenantId = tenant };
            db.Add(bot);
        }
        bot.Version = checked(bot.Version + 1);
        try { bot.ProtectedToken = PortfolioProtection.Bot(protection, bot).Protect(request.Token); }
        catch (CryptographicException) { throw KeyUnavailable(); }
        foreach (var route in await db.Set<PortfolioDestination>().Where(d => d.TenantId == tenant && d.Enabled).ToListAsync(ct))
        {
            route.Enabled = false;
            route.Version = checked(route.Version + 1);
        }
        var result = await Save(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private sealed record VerifiedTopic(Guid Id, CatalogTopic Destination, DateTimeOffset ExpiresAt);
    private IDataProtector Tests(PortfolioActor caller) =>
        protection.CreateProtector($"MarketEdge.PortfolioTopicTest.v1:{caller.TenantId:D}:{caller.PrincipalId:D}");

    private async Task<(PortfolioBot Bot, PortfolioDestination? Existing, long Chat)> Target(
        Guid tenant, CatalogTopic request, Guid id, CancellationToken ct)
    {
        Label(request.Name);
        if (request.ChatId is null || !Regex.IsMatch(request.ChatId, @"\A-100[1-9][0-9]{0,12}\z")
            || !long.TryParse(request.ChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chat)
            || chat < -4_503_599_627_370_495 || request.MessageThreadId < 2)
            throw new PortfolioError(400, "Use a private group and a non-General forum topic.");
        var bot = await db.Set<PortfolioBot>().AsNoTracking().SingleOrDefaultAsync(b => b.TenantId == tenant, ct);
        if (bot is null || bot.Version != request.BotVersion) throw Changed();
        var topics = db.Set<PortfolioDestination>().Where(d => d.TenantId == tenant);
        var existing = await topics.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (existing?.Id != request.Id || (existing?.Version ?? 0) != request.Version
            || await topics.AnyAsync(d => d.Id != id && d.ChatId == chat && d.ThreadId == request.MessageThreadId, ct))
            throw Changed();
        return (bot, existing, chat);
    }

    [HttpPost("destinations/test")]
    public async Task<TelegramTopicTestResult> TestTopic(CatalogTopic request, CancellationToken ct)
    {
        var caller = Caller();
        var id = request.Id ?? Guid.NewGuid();
        var (bot, _, chat) = await Target(caller.TenantId, request, id, ct);
        string token;
        try { token = PortfolioProtection.Bot(protection, bot).Unprotect(bot.ProtectedToken); }
        catch (CryptographicException) { throw KeyUnavailable(); }
        try { await sender.TestAsync(token, chat, request.MessageThreadId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is PortfolioError or HttpRequestException or OperationCanceledException)
        { throw new PortfolioError(422, "Telegram did not confirm delivery to the requested topic."); }

        var verified = new VerifiedTopic(id, request, clock.GetUtcNow().AddMinutes(10));
        return new(Tests(caller).Protect(JsonSerializer.Serialize(verified)), verified.ExpiresAt);
    }

    [HttpPut("destinations")]
    public async Task<IActionResult> ConfirmTopic(CatalogTopicSave request, CancellationToken ct)
    {
        var caller = Caller();
        if (string.IsNullOrEmpty(request.Receipt)) throw InvalidTest();
        VerifiedTopic? verified;
        try { verified = JsonSerializer.Deserialize<VerifiedTopic>(Tests(caller).Unprotect(request.Receipt)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { throw InvalidTest(); }
        if (verified is null || verified.Destination != request.Destination || verified.ExpiresAt <= clock.GetUtcNow())
            throw InvalidTest();

        // The tested ID is also the insert key. A create receipt cannot be replayed after retargeting that row.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var (_, existing, chat) = await Target(caller.TenantId, request.Destination, verified.Id, ct);
        var topic = existing ?? new PortfolioDestination { Id = verified.Id, TenantId = caller.TenantId };
        topic.Name = request.Destination.Name.Trim();
        topic.ChatId = chat;
        topic.ThreadId = request.Destination.MessageThreadId;
        topic.BotVersion = request.Destination.BotVersion;
        topic.Enabled = true;
        topic.Version = checked(topic.Version + 1);
        if (existing is null) db.Add(topic);
        var result = await Save(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    [HttpPost("destinations/{id:guid}/disable")]
    public async Task<IActionResult> DisableTopic(Guid id, CatalogTopicDisable request, CancellationToken ct)
    {
        var tenant = Caller().TenantId;
        var topic = await db.Set<PortfolioDestination>().SingleOrDefaultAsync(d => d.TenantId == tenant && d.Id == id, ct);
        if (topic is null || topic.Version != request.Version) throw Changed();
        topic.Enabled = false;
        topic.Version = checked(topic.Version + 1);
        return await Save(ct);
    }
}
