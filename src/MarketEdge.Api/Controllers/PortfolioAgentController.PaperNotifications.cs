using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfolioAgentController
{
    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("paper-notifications/{runId:guid}/deliver")]
    [RequestSizeLimit(0)]
    public Task<TelegramPaperNotification> DeliverPaperNotification(Guid id, Guid runId,
        [FromServices] TelegramSettingsService telegram, [FromServices] ITelegramTopicTestSender sender,
        CancellationToken ct)
    {
        if (Request.Query.Count != 0 || Request.ContentLength > 0 ||
            HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
            Request.Headers.ContainsKey("Transfer-Encoding") ||
            Request.Headers.ContainsKey("X-MarketEdge-Schedule-Job") ||
            Request.Headers.ContainsKey("X-MarketEdge-Watchlist-Run") ||
            Request.Headers.ContainsKey("X-MarketEdge-Native-Schedule-Version"))
            throw new PortfolioError(400, "Saved paper notification delivery accepts no inputs or invocation guards.");
        return telegram.DeliverSavedPaperAsync(Actor(), id, runId, config, service, sender, ct);
    }
}
