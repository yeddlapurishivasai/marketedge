using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record BrokerSetup(string Broker, string Label, string KeyId, string Secret, bool UsesTotp);
public sealed record BrokerLogin(string? Code, bool AllowOrders = false);
public sealed record BrokerAccountView(Guid Id, string Broker, string Label, string? MaskedId, bool UsesTotp,
    string Status, DateTimeOffset? LoginAt, DateTimeOffset? ExpiresAt, bool IsDataDefault);

internal sealed record BrokerKeys(string KeyId, string Secret)
{
    public void ValidateSahi()
    {
        if (!KeyId.StartsWith("pk_", StringComparison.Ordinal) || KeyId.Length <= "pk_".Length)
            throw new PortfolioError(400, "Enter the full Sahi API key starting with pk_, not the account label or client ID.");
        if (!Secret.StartsWith("sahi_sk_", StringComparison.Ordinal) || Secret.Length <= "sahi_sk_".Length)
            throw new PortfolioError(400, "Enter the matching Sahi API secret starting with sahi_sk_, not an authenticator setup key.");
    }
}
internal sealed record SessionToken(string KeyId, string Token, bool SahiOrders = false);
internal sealed record VerifiedLogin(string UserId, string Token, DateTimeOffset ExpiresAt, bool SahiOrders = false);
internal sealed record KiteChallenge(Guid TenantId, Guid OwnerId, Guid AccountId, Guid Version, string State, DateTimeOffset Until);

public sealed class BrokerSessions(MarketEdgeDbContext db, IDataProtectionProvider protection, TimeProvider clock)
{
    private IQueryable<BrokerAccount> Owned(PortfolioActor owner) => db.BrokerAccounts.Where(a =>
        a.TenantId == owner.TenantId && a.OwnerId == owner.PrincipalId && a.Market == "india");

    internal Task<string?> MemberRoleAsync(Authentication.MarketEdgeAccess access, Guid tenant, Guid id, CancellationToken ct) =>
        access.RoleAsync(db, tenant, id, ct);

    private async Task EnsureIdleAsync(Guid id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (await db.Set<Authorization>().AnyAsync(a => a.AccountId == id &&
            (a.SelectionVersion != null && a.RevokedAt == null && a.ExpiresAt > now ||
             db.Set<ExecutionIntent>().Any(i => i.AuthorizationId == a.Id && i.Active)), ct))
            throw new PortfolioError(409, "Stop Live and resolve outstanding orders before changing this account.");
    }

    private IDataProtector Protector(BrokerAccount a, string purpose) => protection.CreateProtector(
        $"MarketEdge.Broker.v1:{a.TenantId:D}:{a.OwnerId:D}:{a.Market}:{a.Broker}:{a.Id:D}:{purpose}");

    internal BrokerKeys Keys(BrokerAccount account)
    {
        if (account.ProtectedCredentials is null) throw new PortfolioError(409, "Set up this broker account first.");
        return JsonSerializer.Deserialize<BrokerKeys>(Protector(account, "keys").Unprotect(account.ProtectedCredentials))
            ?? throw new CryptographicException("Broker configuration is unreadable.");
    }

    internal async Task<BrokerAccount> GetAsync(PortfolioActor owner, Guid id, CancellationToken ct) =>
        await Owned(owner).SingleOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new PortfolioError(404, "Broker account not found.");

    private static BrokerAccountView View(BrokerAccount a) => new(a.Id, a.Broker, a.Label,
        a.BrokerUserId is { } id ? "***" + id[Math.Max(1, id.Length - 4)..] : null,
        a.UsesTotp, a.Status, a.LoginAt, a.ExpiresAt, a.IsDataDefault);

    public async Task<BrokerAccountView[]> ListAsync(PortfolioActor owner, CancellationToken ct)
    {
        var rows = await Owned(owner).OrderByDescending(a => a.IsDataDefault).ThenBy(a => a.Label).ToArrayAsync(ct);
        foreach (var row in rows.Where(Expired)) Clear(row, "relogin-required");
        await SaveAsync(ct);
        return rows.Select(View).ToArray();
    }

    private bool Expired(BrokerAccount a) => a.Status == "connected" &&
        (a.ExpiresAt is null || a.ExpiresAt <= clock.GetUtcNow() || a.ProtectedToken is null);

    private static void Clear(BrokerAccount a, string status)
    {
        a.Version = Guid.NewGuid();
        a.ProtectedToken = null;
        a.Status = status;
    }

    public async Task<BrokerAccountView> ConfigureAsync(PortfolioActor owner, Guid? id, BrokerSetup setup, CancellationToken ct)
    {
        if (setup.Broker is not ("zerodha" or "sahi") || setup.UsesTotp && setup.Broker != "sahi" ||
            string.IsNullOrWhiteSpace(setup.Label) || setup.Label.Length > 80 ||
            !KiteRead.CredentialPart(setup.KeyId) || !KiteRead.CredentialPart(setup.Secret))
            throw new PortfolioError(400, "Provide a broker, label, key and secret in the expected format.");
        var keys = new BrokerKeys(setup.KeyId, setup.Secret);
        if (setup.Broker == "sahi") keys.ValidateSahi();
        var a = id.HasValue ? await GetAsync(owner, id.Value, ct) : new BrokerAccount
        {
            TenantId = owner.TenantId, OwnerId = owner.PrincipalId, Broker = setup.Broker, Label = setup.Label.Trim()
        };
        if (a.Broker != setup.Broker) throw new PortfolioError(400, "Add a separate account for another broker.");
        if (id.HasValue) await EnsureIdleAsync(a.Id, ct);
        if (!id.HasValue) db.Add(a);
        a.Label = setup.Label.Trim();
        a.UsesTotp = setup.UsesTotp;
        a.ProtectedCredentials = Protector(a, "keys").Protect(JsonSerializer.Serialize(keys));
        Clear(a, "disconnected");
        a.LoginAt = a.ExpiresAt = null;
        await SaveAsync(ct);
        return View(a);
    }

    public async Task SetDefaultAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var next = await GetAsync(owner, id, ct);
        if (next.BrokerUserId is null || next.Status != "connected" || Expired(next))
            throw new PortfolioError(409, "Log in to this account before selecting it.");
        var previous = await Owned(owner).SingleOrDefaultAsync(a => a.IsDataDefault, ct);
        if (previous is not null && previous.Id != id)
        {
            await EnsureIdleAsync(previous.Id, ct);
            previous.IsDataDefault = false;
            previous.Version = Guid.NewGuid();
            await SaveAsync(ct);
        }
        await EnsureIdleAsync(next.Id, ct);
        next.IsDataDefault = true;
        next.Version = Guid.NewGuid();
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DisconnectAsync(PortfolioActor owner, Guid id, bool remove, CancellationToken ct)
    {
        var a = await GetAsync(owner, id, ct);
        await EnsureIdleAsync(id, ct);
        if (remove)
        {
            db.RemoveRange(await db.Set<LiveSelection>().Where(s => s.AccountId == id).ToArrayAsync(ct));
            if (await db.Set<Authorization>().AnyAsync(x => x.AccountId == id, ct))
            {
                // Keep the identity referenced by the execution audit, never the login material.
                Clear(a, "setup-required");
                a.ProtectedCredentials = null;
                a.LoginAt = a.ExpiresAt = null;
                a.IsDataDefault = false;
            }
            else db.Remove(a);
        }
        else Clear(a, a.ProtectedCredentials is null ? "setup-required" : "disconnected");
        await SaveAsync(ct);
    }

    internal async Task AdvanceAsync(BrokerAccount a, CancellationToken ct)
    {
        a.Version = Guid.NewGuid();
        await SaveAsync(ct);
    }

    internal async Task ConnectAsync(BrokerAccount a, VerifiedLogin login, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (login.ExpiresAt <= now || string.IsNullOrWhiteSpace(login.UserId) || login.UserId.Length > 100 ||
            string.IsNullOrWhiteSpace(login.Token) || login.Token.Any(char.IsControl))
            throw new PortfolioError(502, "Broker returned an incomplete or expired login.");
        if (a.BrokerUserId is not null && a.BrokerUserId != login.UserId)
            throw new PortfolioError(409, "The broker returned a different account. Log in with the linked account.");
        var accounts = Owned(new PortfolioActor(a.TenantId, a.OwnerId));
        if (await accounts.AnyAsync(b => b.Id != a.Id && b.Broker == a.Broker && b.BrokerUserId == login.UserId, ct))
            throw new PortfolioError(409, "This account is already linked. Use the existing account in Broker Login.");
        if (a.Broker == "zerodha" && a.BrokerUserId is null &&
            !await accounts.AnyAsync(b => b.IsDataDefault || b.Broker == "zerodha" && b.BrokerUserId != null, ct))
            a.IsDataDefault = true;
        a.BrokerUserId = login.UserId;
        var token = new SessionToken(a.Broker == "zerodha" ? Keys(a).KeyId : "", login.Token, login.SahiOrders);
        a.ProtectedToken = Protector(a, "session").Protect(JsonSerializer.Serialize(token));
        a.Status = "connected";
        a.LoginAt = now;
        a.ExpiresAt = login.ExpiresAt;
        await AdvanceAsync(a, ct);
    }

    internal async Task<(BrokerAccount Account, string Key, string Token)> DataAsync(PortfolioActor owner, CancellationToken ct,
        Guid? accountId = null, bool requireSahiOrders = false)
    {
        var a = await Owned(owner).AsNoTracking().SingleOrDefaultAsync(b =>
            accountId.HasValue ? b.Id == accountId : b.IsDataDefault, ct);
        if (a is null || a.Status != "connected") throw new PortfolioError(409, "relogin-required");
        if (Expired(a)) throw await RejectAsync(a, ct, accountId);
        try
        {
            var session = JsonSerializer.Deserialize<SessionToken>(Protector(a, "session").Unprotect(a.ProtectedToken!))
                ?? throw new CryptographicException("Broker session is unreadable.");
            if (requireSahiOrders && (a.Broker != "sahi" || !accountId.HasValue || !session.SahiOrders))
                throw new PortfolioError(403, "Log in to this Sahi account with order access before starting live execution.");
            return (a, session.KeyId, session.Token);
        }
        catch (Exception e) when (e is CryptographicException or JsonException)
        { throw new PortfolioError(503, "broker-credential-unavailable"); }
    }

    private IQueryable<BrokerAccount> Current(BrokerAccount a, Guid? accountId) => db.BrokerAccounts.Where(b =>
        b.Id == a.Id && b.TenantId == a.TenantId && b.OwnerId == a.OwnerId &&
        (accountId.HasValue ? b.Id == accountId : b.IsDataDefault) && b.Status == "connected" && b.Version == a.Version);

    internal async Task CheckAsync(BrokerAccount a, CancellationToken ct, Guid? accountId = null)
    {
        if (Expired(a)) throw await RejectAsync(a, ct, accountId);
        if (!await Current(a, accountId).AnyAsync(ct)) throw new PortfolioError(409, "broker-session-changed");
    }

    internal async Task<PortfolioError> RejectAsync(BrokerAccount a, CancellationToken ct, Guid? accountId = null)
    {
        var version = Guid.NewGuid();
        var affected = await Current(a, accountId).ExecuteUpdateAsync(set => set
            .SetProperty(b => b.Status, "relogin-required").SetProperty(b => b.ProtectedToken, (string?)null)
            .SetProperty(b => b.Version, version), ct);
        return new PortfolioError(409, affected == 1 ? "relogin-required" : "broker-session-changed");
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new PortfolioError(409, "Broker account changed. Refresh and retry."); }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        { throw new PortfolioError(409, "Account already linked or default changed. Refresh and retry."); }
    }
}
