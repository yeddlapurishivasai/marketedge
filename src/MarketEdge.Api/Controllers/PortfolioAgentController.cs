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

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("manual-paper-run")]
    [RequestSizeLimit(0)]
    public async Task<object> ManualPaperRun(Guid id, [FromServices] OptionsSettings settings,
        [FromServices] OptionsTokenCipher cipher, [FromServices] IKiteSwingCandleClient kite,
        [FromServices] IManualYahooCandle yahoo, [FromServices] TelegramSettingsService telegram,
        [FromServices] ITelegramTopicTestSender sender, CancellationToken ct)
    {
        if (Request.Query.Count != 0 || Request.ContentLength > 0 || Request.Headers.ContainsKey("Transfer-Encoding"))
            throw new PortfolioError(400, "Manual paper run accepts no inputs.");
        var actor = Actor();
        var result = await service.RunManualPaperAsync(actor, id, settings, cipher, kite, yahoo, context, ct);
        if (actor.NativeScheduleVersion.HasValue && result is SwingRunResult run)
            return run with { Telegram = await telegram.DeliverNativePaperAsync(actor, id, run, config, service, sender, ct) };
        return result;
    }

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
        var actor = PortfolioIdentity.Actor(User);
        if (Request.Headers.TryGetValue("X-MarketEdge-Native-Schedule-Version", out var nativeVersion))
        {
            if (ControllerContext.ActionDescriptor.ActionName != "ManualPaperRun" || nativeVersion.Count != 1 ||
                !int.TryParse(nativeVersion[0], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1 ||
                Request.Headers.ContainsKey("X-MarketEdge-Watchlist-Run"))
                throw new PortfolioError(400, "Invalid native paper schedule guard.");
            actor = actor with { NativeScheduleVersion = version };
        }
        if (Request.Headers.TryGetValue("X-MarketEdge-Watchlist-Run", out var run))
        {
            if (run.Count != 1 || !Guid.TryParseExact(run[0], "D", out var id) || id == Guid.Empty ||
                Request.Headers.ContainsKey("X-MarketEdge-Schedule-Job") || Request.Query.ContainsKey("scheduledSession"))
                throw new PortfolioError(400, "Invalid interactive watchlist invocation.");
            actor = actor with { WatchlistRunId = id };
        }
        if (!Request.Headers.TryGetValue("X-MarketEdge-Schedule-Job", out var value)) return actor;
        if (value.Count != 1 || !Guid.TryParseExact(value[0], "D", out var job) || job == Guid.Empty)
            throw new PortfolioError(400, "Invalid scheduled job guard.");
        var route = ControllerContext.ActionDescriptor.ActionName;
        if (route is not ("Screen" or "ReserveScreenBudget" or "Finalists" or "SubmitFinalists" or "Reconcile"
            or "State" or "KiteCandle" or "Tick" or "ManualPaperRun"))
            throw new PortfolioError(403, "Not a scheduled job operation.");
        if (route is "Screen" or "ReserveScreenBudget" or "Finalists" or "SubmitFinalists" or "Reconcile")
        {
            if (!Request.Query.TryGetValue("scheduledSession", out var date) || date.Count != 1
                || !DateOnly.TryParseExact(date[0], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
                throw new PortfolioError(400, "Guarded planner requests require the expected exchange session.");
        }
        return actor with { ScheduleJobId = job };
    }
}
