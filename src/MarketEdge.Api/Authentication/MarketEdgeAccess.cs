using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Authentication;

[PrimaryKey(nameof(TenantId), nameof(ObjectId))]
public sealed class MarketEdgeUser
{
    public Guid TenantId { get; init; }
    public Guid ObjectId { get; init; }
    public required string DisplayName { get; init; }
    public required string Email { get; init; }
    public string Role { get; set; } = "User";
    public bool Enabled { get; set; }
    [ConcurrencyCheck] public int Version { get; set; }
}

public sealed record MarketEdgeAccessChange(Guid Id, Guid TenantId, Guid ObjectId, Guid ActorId,
    string Role, bool Enabled, int Version, DateTimeOffset At);

public sealed record MarketEdgeAccess(Guid TenantId, Guid RootAdminObjectId)
{
    public static MarketEdgeAccess From(IConfiguration config)
    {
        Guid.TryParse(config["AzureAd:TenantId"], out var tenant);
        Guid.TryParse(config["MarketEdge:RootAdminObjectId"], out var root);
        return new(tenant, root);
    }

    public bool Configured => TenantId != Guid.Empty && RootAdminObjectId != Guid.Empty;

    public async Task<string?> RoleAsync(MarketEdgeDbContext db, Guid tenant, Guid user, CancellationToken ct)
    {
        if (!Configured || tenant != TenantId || user == Guid.Empty) return null;
        if (user == RootAdminObjectId) return "Admin";
        return await db.MarketEdgeUsers.Where(x => x.TenantId == tenant && x.ObjectId == user && x.Enabled)
            .Select(x => x.Role).SingleOrDefaultAsync(ct);
    }

    public static PortfolioActor Caller(HttpContext context) =>
        context.Items[typeof(PortfolioActor)] is PortfolioActor actor ? actor : PortfolioIdentity.Actor(context.User);
}

public sealed class MarketEdgeAccessMiddleware(RequestDelegate next, ILogger<MarketEdgeAccessMiddleware> logger)
{
    internal static bool Allowed(string controller, string action, string method, string? role)
    {
        if (controller == "Auth") return true;
        if (role == "Admin") return true;
        if (controller is "Users" or "Database" or "PortfolioCatalog" or "SwingShadow") return false;
        if (controller is "Brokers" or "Execution") return role == "User";
        if (method != "GET") return false;
        if (action is "GetStage2Schedule" or "GetFundamentalsSchedule" or "Schedule" ||
            controller == "Scanners" && action == "GetSchedule") return false;
        if (controller == "Breakouts" && action == "GetScoringWeights") return false;
        if (controller == "Portfolios") return role == "User" && action is
            "List" or "Detail" or "Activity" or "Monitor" or "NightlyRuns" or "Scalping" or "ScalpRun" or "Simulation" or "Simulations";
        return controller is "AiAnalysis" or "AiCandidates" or "Breakouts" or "Fundamentals" or "Ingestion"
            or "Jobs" or "Lookup" or "Regime" or "Scanners" or "Sectors" or "Stage4Analysis" or "Stocks";
    }

    public async Task InvokeAsync(HttpContext context, MarketEdgeDbContext db, AuthOptions auth, MarketEdgeAccess access,
        IHostEnvironment host)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action ||
            endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null)
        {
            await next(context);
            return;
        }
        if (action.ControllerName == "Database" && (!host.IsDevelopment() ||
            context.Connection.RemoteIpAddress is not { } address ||
            !System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!auth.Enabled)
        {
            if (action.ControllerName is "Users" or "Execution" || access.Configured || !host.IsDevelopment())
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
            return;
        }
        var principal = context.User;
        string? role = null;
        if (PortfolioIdentity.HasScope(principal, "access_as_user") && !principal.HasClaim("idtyp", "app"))
        {
            try
            {
                var actor = PortfolioIdentity.Actor(principal);
                role = await access.RoleAsync(db, actor.TenantId, actor.PrincipalId, context.RequestAborted);
                if (role is "Admin" or "User")
                    context.Items[typeof(PortfolioActor)] = actor with { ApplicationRole = role };
                else
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            catch (PortfolioError e)
            {
                context.Response.StatusCode = e.Status;
                return;
            }
            catch (DbException e)
            {
                logger.LogError(e, "MarketEdge membership lookup failed.");
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
        }
        else if (!auth.AppRoleList.Any(r => PortfolioIdentity.HasAppRole(principal, r)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!Allowed(action.ControllerName, action.ActionName, context.Request.Method, role))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        await next(context);
    }
}
