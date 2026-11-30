using System.Security.Claims;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.Authentication;

public static class TelegramAuthorization
{
    private static PortfolioActor Authenticated(ClaimsPrincipal caller, IConfiguration config, AuthOptions auth)
    {
        PortfolioIdentity.RequireFeature(config);
        if (!auth.Enabled || caller.Identity?.IsAuthenticated != true)
            throw new PortfolioError(401, "Telegram integration requires Entra authentication.");
        return PortfolioIdentity.Actor(caller);
    }

    public static PortfolioActor Owner(ClaimsPrincipal caller, IConfiguration config, AuthOptions auth)
    {
        var actor = Authenticated(caller, config, auth);
        if (!PortfolioIdentity.HasScope(caller, "access_as_user")) throw new PortfolioError(403, "A delegated owner is required.");
        return actor;
    }

    public static PortfolioActor Planner(ClaimsPrincipal caller, IConfiguration config, AuthOptions auth)
    {
        var actor = Authenticated(caller, config, auth);
        if (!PortfolioIdentity.HasAppRole(caller, PortfolioIdentity.Planning)
            || PortfolioIdentity.HasAppRole(caller, PortfolioIdentity.TelegramTransport))
            throw new PortfolioError(403, "A planning workload is required.");
        return actor;
    }

    public static PortfolioActor Transport(ClaimsPrincipal caller, IConfiguration config, AuthOptions auth)
    {
        var actor = Authenticated(caller, config, auth);
        var mappings = config.GetSection("Portfolios:Telegram:Transports");
        // App Service rejects hyphens in setting names. Keep dashed GUIDs compatible with file-based config.
        var compact = mappings[$"{actor.TenantId:N}:{actor.PrincipalId:N}"];
        var dashed = mappings[$"{actor.TenantId:D}:{actor.PrincipalId:D}"];
        if (!PortfolioIdentity.HasAppRole(caller, PortfolioIdentity.TelegramTransport)
            || PortfolioIdentity.HasAppRole(caller, PortfolioIdentity.Planning) || PortfolioIdentity.HasAppRole(caller, PortfolioIdentity.Execution)
            || !Guid.TryParse(compact ?? dashed, out var owner)
            || (dashed is not null && (!Guid.TryParse(dashed, out var legacyOwner) || legacyOwner != owner))
            || owner == Guid.Empty || owner == actor.PrincipalId)
            throw new PortfolioError(403, "A dedicated owner-bound Telegram workload is required.");
        return new(actor.TenantId, owner);
    }
}
