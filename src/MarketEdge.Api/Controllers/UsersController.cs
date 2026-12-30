using System.Data;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Controllers;

public sealed record ChangeAccess(string Role, bool Enabled, int Version, string? DisplayName = null);

[ApiController, Route("api/admin/users"), ServiceFilter(typeof(PortfolioExceptionFilter))]
public sealed class UsersController(MarketEdgeDbContext db, MarketEdgeAccess access, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<object> List(CancellationToken ct) => new
    {
        access.RootAdminObjectId,
        Users = await db.MarketEdgeUsers.AsNoTracking().Where(x => x.TenantId == access.TenantId &&
            x.ObjectId != access.RootAdminObjectId).OrderBy(x => x.DisplayName).ThenBy(x => x.ObjectId)
            .Select(x => new { x.ObjectId, x.DisplayName, x.Role, x.Enabled, x.Version }).ToArrayAsync(ct)
    };

    [HttpPut("{id}")]
    public async Task<IActionResult> Save(Guid id, ChangeAccess input, CancellationToken ct)
    {
        if (input.Role is not ("Admin" or "User") || id == Guid.Empty || input.Version < 0)
            throw new PortfolioError(400, "Invalid user or role.");
        if (id == access.RootAdminObjectId) throw new PortfolioError(409, "The root Admin is managed by deployment.");
        var actor = MarketEdgeAccess.Caller(HttpContext);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await access.RoleAsync(db, actor.TenantId, actor.PrincipalId, ct) != "Admin")
            throw new PortfolioError(403, "Admin access required.");
        var member = await db.MarketEdgeUsers.FindAsync([access.TenantId, id], ct);
        if (member != null && input.Version == 0)
            throw new PortfolioError(409, "This object ID is already listed. Manage the existing user under Access.");
        if ((member?.Version ?? 0) != input.Version) throw new PortfolioError(409, "Access changed. Refresh before editing.");
        if (member == null)
        {
            var name = input.DisplayName?.Trim();
            if (!input.Enabled) throw new PortfolioError(400, "New users must be enabled.");
            if (string.IsNullOrEmpty(name) || name.Length > 256 || name.Any(char.IsControl))
                throw new PortfolioError(400, "Enter a display name of 1 to 256 characters.");
            // The existing schema requires an email, but manual grants only collect a name and object ID.
            member = new MarketEdgeUser { TenantId = access.TenantId, ObjectId = id, DisplayName = name, Email = "" };
            db.Add(member);
        }
        member.Role = input.Role;
        member.Enabled = input.Enabled;
        member.Version++;
        if (!member.Enabled)
        {
            var now = clock.GetUtcNow();
            await db.Set<Authorization>().Where(a => a.TenantId == access.TenantId && a.OwnerId == id &&
                a.RevokedAt == null && a.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RevokedAt, now).SetProperty(a => a.Version, Guid.NewGuid()), ct);
        }
        db.Add(new MarketEdgeAccessChange(Guid.NewGuid(), access.TenantId, id, actor.PrincipalId,
            member.Role, member.Enabled, member.Version, clock.GetUtcNow()));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }
}
