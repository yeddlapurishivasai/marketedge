using System.Net;
using System.Security.Claims;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/portfolios")]
[ServiceFilter(typeof(PortfolioExceptionFilter))]
public sealed class PortfoliosController(PortfolioService service, IConfiguration config,
    IHostEnvironment host, AuthOptions auth) : ControllerBase
{
    [HttpGet]
    public Task<PortfolioSummary[]> List(CancellationToken ct) => service.ListAsync(Owner(), ct);

    [HttpPost]
    public Task<PortfolioSummary> Create(PortfolioCreateRequest request, CancellationToken ct) =>
        service.CreateAsync(Owner(), request, ct);

    [HttpGet("{id:guid}")]
    public Task<object> Detail(Guid id, CancellationToken ct) => service.DetailAsync(Owner(), id, ct);

    [HttpPut("{id:guid}/settings")]
    public Task<PortfolioSummary> Settings(Guid id, PortfolioSettingsRequest request, CancellationToken ct) =>
        service.SettingsAsync(Owner(), id, request, ct);

    [HttpPost("{id:guid}/watchlist/run")]
    public Task<PortfolioPlanResult> RunWatchlist(Guid id, [FromServices] SwingPortfolioContextService context,
        [FromServices] IAzureAiFoundryClient foundry, [FromServices] ILogger<PortfolioService> logger, CancellationToken ct) =>
        service.RunWatchlistAsync(Owner(), id, context, foundry, logger, ct);

    [HttpPost("{id:guid}/capital")]
    public Task<PortfolioSummary> Capital(Guid id, PortfolioCapitalRequest request, CancellationToken ct) =>
        service.AdjustAsync(Owner(), id, request, ct);

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Archive(Guid id, CancellationToken ct)
    { await service.ArchiveAsync(Owner(), id, ct); return NoContent(); }

    [HttpDelete("{id:guid}/watchlist/{itemId:guid}")]
    public async Task<IActionResult> RemoveWatchlist(Guid id, Guid itemId, CancellationToken ct)
    { await service.RemoveItemAsync(Owner(), id, itemId, ct); return NoContent(); }

    [HttpDelete("{id:guid}/positions/{positionId:guid}")]
    public async Task<IActionResult> Void(Guid id, Guid positionId, CancellationToken ct)
    { await service.VoidAsync(Owner(), id, positionId, ct); return NoContent(); }

    [HttpPost("{id:guid}/positions/{positionId:guid}/close")]
    public Task<PortfolioCommand> Close(Guid id, Guid positionId, PortfolioCloseRequest request, CancellationToken ct) =>
        service.RequestCloseAsync(Owner(), id, positionId, request.RequestId, ct);

    [HttpDelete("{id:guid}/commands/{commandId:guid}")]
    public async Task<IActionResult> Cancel(Guid id, Guid commandId, CancellationToken ct)
    { await service.CancelCloseAsync(Owner(), id, commandId, ct); return NoContent(); }

    [HttpPost("{id:guid}/positions/{positionId:guid}/close-simulated")]
    public Task<SimulatedPositionResult> CloseSimulated(Guid id, Guid positionId, CloseSimulatedPositionRequest request, CancellationToken ct) =>
        service.OwnerCloseSimulatedAsync(Owner(), id, positionId, request, ct);

    [HttpPut("{id:guid}/grants/{principalId:guid}")]
    public async Task<IActionResult> Grant(Guid id, Guid principalId, PortfolioGrantRequest request, CancellationToken ct)
    { await service.SetGrantAsync(Owner(), id, principalId, request, ct); return NoContent(); }

    private PortfolioActor Owner()
    {
        PortfolioIdentity.RequireFeature(config);
        if (!auth.Enabled && host.IsDevelopment() && HttpContext.Connection.RemoteIpAddress is { } address
            && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
            return new PortfolioActor(Guid.Empty, Guid.Empty);
        if (User.Identity?.IsAuthenticated != true) throw new PortfolioError(401, "User sign-in is required.");
        if (!PortfolioIdentity.HasScope(User, "access_as_user"))
            throw new PortfolioError(403, "A delegated user token is required.");
        return PortfolioIdentity.Actor(User);
    }
}

public static class PortfolioIdentity
{
    public const string Planning = "Portfolio.Plan";
    public const string Execution = "Portfolio.Execute";

    public static bool HasScope(ClaimsPrincipal caller, string scope) =>
        Scopes(caller).Contains(scope, StringComparer.Ordinal);

    private static IEnumerable<string> Scopes(ClaimsPrincipal caller) => caller.Claims
        .Where(c => c.Type is "scp" or "http://schemas.microsoft.com/identity/claims/scope")
        .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static bool HasAppRole(ClaimsPrincipal caller, string role) => !Scopes(caller).Any()
        && !caller.Claims.Any(c => c.Type == "idtyp" && c.Value != "app")
        && caller.Claims.Any(c => (c.Type is "roles" or "role" || c.Type == ClaimTypes.Role) && c.Value == role);

    public static PortfolioActor Actor(ClaimsPrincipal caller)
    {
        if (!Guid.TryParse(caller.FindFirstValue("tid")
                ?? caller.FindFirstValue("http://schemas.microsoft.com/identity/claims/tenantid"), out var tenant)
            || !Guid.TryParse(caller.FindFirstValue("oid")
                ?? caller.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier"), out var id)
            || tenant == Guid.Empty || id == Guid.Empty)
            throw new PortfolioError(403, "Tenant and directory object identity are required.");
        return new PortfolioActor(tenant, id);
    }

    public static void RequireFeature(IConfiguration config)
    {
        if (!config.GetValue<bool>("Portfolios:Enabled")) throw new PortfolioError(404, "Claw Portfolios are not enabled.");
    }
}

public sealed class PortfolioExceptionFilter(ILogger<PortfolioExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var (status, detail) = context.Exception switch
        {
            PortfolioError error => (error.Status, error.Message),
            DbUpdateConcurrencyException => (409, "Portfolio changed. Refresh and retry."),
            DbUpdateException => (503, "Portfolio data could not be saved."),
            System.Data.Common.DbException => (503, "The portfolio database is unavailable."),
            _ => (0, string.Empty)
        };
        if (status == 0) return;
        if (status >= 500) logger.LogError(context.Exception, "Paper portfolio database operation failed.");
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = detail }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
