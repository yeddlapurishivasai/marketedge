using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/portfolios/{id:guid}/agent")]
[ServiceFilter(typeof(PortfolioExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class PortfolioAgentController(PortfolioService service, SwingPortfolioContextService context,
    IConfiguration config, AuthOptions auth) : ControllerBase
{
    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("calendar")]
    public Task<ClawSessionCalendar> Calendar(Guid id, [FromQuery] DateOnly from, [FromQuery] DateOnly through,
        CancellationToken ct) => service.ReadPlanningCalendarAsync(Actor(), id, from, through, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("screen/reserve")]
    [RequestSizeLimit(1024)]
    public Task<WatchlistBudgetPermit> ReserveScreenBudget(Guid id, WatchlistBudgetRequest request,
        CancellationToken ct, [FromQuery] DateOnly? scheduledSession = null) =>
        service.ReserveWatchlistBudgetAsync(Actor(), id, request, context, ct, scheduledSession);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("context")]
    public IActionResult Context() => RetiredPlanningRoute();

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("watchlist/reconcile")]
    public Task<WatchlistReconciliation> Reconcile(Guid id, CancellationToken ct, [FromQuery] DateOnly? scheduledSession = null) =>
        service.ReconcilePlanningWatchlistAsync(Actor(), id, ct, scheduledSession);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("plan")]
    public IActionResult Plan() => RetiredPlanningRoute();

    private IActionResult RetiredPlanningRoute()
    {
        _ = Actor();
        return StatusCode(StatusCodes.Status410Gone, new { error = "Use the paired screen and finalists planning routes." });
    }

    [Authorize(Policy = PortfolioIdentity.Execution)]
    [HttpGet("state")]
    public Task<object> State(Guid id, CancellationToken ct) => service.AgentStateAsync(Actor(), id, ct);

    [Authorize(Policy = PortfolioIdentity.Execution)]
    [HttpGet("kite-candle")]
    public async Task<ActionResult<PortfolioObservedPrice>> KiteCandle(Guid id, [FromQuery] string ticker,
        [FromQuery] DateTimeOffset windowEnd, [FromServices] OptionsSettings settings,
        [FromServices] OptionsTokenCipher cipher, [FromServices] IKiteSwingCandleClient kite, CancellationToken ct)
    {
        var quote = await service.ReadKiteCandleAsync(Actor(), id, ticker, windowEnd, settings, cipher, kite, ct);
        return quote is null ? NoContent() : Ok(quote);
    }

    [Authorize(Policy = PortfolioIdentity.Execution)]
    [HttpPost("tick")]
    public Task<object> Tick(Guid id, PortfolioTickRequest request, CancellationToken ct) =>
        service.ExecuteTickAsync(Actor(), id, request, config.GetValue<bool>("Portfolios:AllowYahooFills"), context, ct);

    [Authorize(Policy = PortfolioIdentity.Execution)]
    [HttpPost("position-actions")]
    [RequestSizeLimit(4096)]
    public async Task<object> PositionAction(Guid id, PaperPositionAction request, CancellationToken ct)
    {
        var actor = Actor();
        return request switch
        {
            PaperPositionAction.List => await service.ReadPositionsAsync(actor, id, ct),
            PaperPositionAction.Entry e => await service.OpenPositionAsync(actor, id, e.Request, ct),
            PaperPositionAction.Update u => await service.UpdatePositionAsync(actor, id, u.PositionId, u.Observation, ct),
            PaperPositionAction.Close c => await service.ClosePositionAsync(actor, id, c.PositionId, c.Observation, ct),
            _ => throw new PortfolioError(400, "Invalid paper position action.")
        };
    }

    private PortfolioActor Actor()
    {
        PortfolioIdentity.RequireFeature(config);
        if (!auth.Enabled || User.Identity?.IsAuthenticated != true)
            throw new PortfolioError(401, "Entra application authentication is required.");
        return PortfolioIdentity.Actor(User);
    }
}
