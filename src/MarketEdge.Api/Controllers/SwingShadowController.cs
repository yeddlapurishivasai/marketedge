using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/{market}/swing-shadow")]
public sealed class SwingShadowController(
    SwingShadowReadinessService readiness, IHostEnvironment environment, IConfiguration configuration) : ControllerBase
{
    [HttpGet("readiness")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<SwingShadowReadinessDto>> GetReadiness(
        string market, [FromQuery] DateOnly? session, CancellationToken ct)
    {
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("SwingShadow:EnableDiagnostics"))
            return NotFound();
        if (market is not ("india" or "us"))
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Market must be 'india' or 'us'.");
        if (session is not { } sessionDate)
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "An exchange session date is required.");

        return Ok(await readiness.InspectAsync(market, sessionDate, ct));
    }
}
