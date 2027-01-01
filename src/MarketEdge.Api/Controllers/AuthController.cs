using System.Security.Claims;
using System.Text.RegularExpressions;
using MarketEdge.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/auth")]
public partial class AuthController(SpaAuthConfig spaConfig, MarketEdgeAccess access, IConfiguration config,
    ILogger<AuthController> logger) : ControllerBase
{
    [GeneratedRegex(@"\Ahttps://mec(?:0[1-9]|[1-9][0-9]+)?\.[a-z0-9-]+\.centralindia\.azurecontainerapps\.io\z")]
    private static partial Regex GatewayOrigin();

    /// <summary>
    /// Public endpoint the SPA calls at startup to discover whether auth is enabled
    /// and, if so, how to configure MSAL. Always anonymous so the app can bootstrap.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("config")]
    public ActionResult<SpaAuthConfig> GetConfig() => Ok(spaConfig);

    /// <summary>
    /// Returns information about the current caller. Protected by the global fallback
    /// policy when auth is enabled; when auth is disabled it reports an anonymous caller.
    /// </summary>
    [HttpGet("me")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Me()
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return Ok(new { authenticated = false });
        }

        var name = User.FindFirstValue("name")
            ?? User.FindFirstValue(ClaimTypes.Name)
            ?? User.FindFirstValue("preferred_username");

        var roles = User.Claims.Where(c => c.Type is "roles" or "role" || c.Type == ClaimTypes.Role)
            .Select(c => c.Value).ToArray();
        var scopes = User.Claims.Where(c => c.Type is "scp" or "http://schemas.microsoft.com/identity/claims/scope")
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var actor = HttpContext.Items[typeof(Services.PortfolioActor)] as Services.PortfolioActor?;
        var applicationRole = actor?.ApplicationRole;

        var isApplication = string.Equals(User.FindFirstValue("idtyp"), "app", StringComparison.OrdinalIgnoreCase)
            || (scopes.Length == 0 && roles.Length > 0);

        var owner = spaConfig.Enabled && access.Configured && !isApplication && scopes.Contains("access_as_user")
            && applicationRole == "Admin" && actor?.TenantId == access.TenantId && actor?.PrincipalId == access.RootAdminObjectId;
        var origin = owner ? config["OpenClaw:PublicOrigin"] : null;
        if (!string.IsNullOrEmpty(origin) && !GatewayOrigin().IsMatch(origin))
        {
            logger.LogError("Invalid OpenClaw:PublicOrigin. Gateway links are disabled.");
            origin = null;
        }

        return Ok(new
        {
            authenticated = true,
            name,
            clientType = isApplication ? "application" : "user",
            applicationRole,
            canManage = applicationRole == "Admin",
            openClaw = string.IsNullOrEmpty(origin) ? null : new
            {
                connect = $"{origin}/.auth/login/aad?post_login_redirect_uri=/settings/mcp",
                chat = $"{origin}/.auth/login/aad?post_login_redirect_uri=/chat"
            },
            roles,
            scopes
        });
    }
}
