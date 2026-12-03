using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfolioAgentController
{
    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("watchlist-review/screen")]
    public Task<object> ReviewScreen(Guid id, CancellationToken ct) =>
        service.NightlyReviewScreenAsync(Actor(), id, context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("watchlist-review/reserve")]
    [RequestSizeLimit(1024)]
    public Task<WatchlistBudgetPermit> ReviewReserve(Guid id, ManualPreviewBudgetRequest request, CancellationToken ct) =>
        service.ReserveNightlyReviewAsync(Actor(), id, new(request.SnapshotId, request.TargetSession), context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("watchlist-review/context")]
    [RequestSizeLimit(4096)]
    public Task<object> ReviewContext(Guid id, ManualPreviewFinalistsRequest request, CancellationToken ct) =>
        service.NightlyReviewContextAsync(Actor(), id, new(request.SnapshotId, request.Tickers), context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("watchlist-review/submit")]
    [RequestSizeLimit(256_000)]
    public async Task<object> ReviewSubmit(Guid id, SubmitWatchlistReview request,
        [FromServices] TelegramSettingsService telegram, [FromServices] ITelegramTopicTestSender sender,
        [FromServices] ILogger<PortfolioAgentController> logger, CancellationToken ct)
    {
        var actor = Actor();
        var result = await service.SubmitNightlyReviewAsync(actor, id, request, context, ct);
        var sent = false;
        try
        {
            await telegram.SendWatchlistAsync(actor, id,
                new(actor.WatchlistRunId!.Value, PlanId: result.PlanId, RunStatus: "reviewed"), config, sender, ct);
            sent = true;
        }
        catch (Exception ex) when (ex is PortfolioError or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nightly watchlist review committed but Telegram confirmation is unavailable for {PortfolioId}.", id);
        }
        return new
        {
            result.Status, result.PlanId, result.PortfolioId, result.TargetSession, result.Revision, result.ReviewedCount,
            result.Added, result.Retained, result.Waiting, result.Suspended, result.Retired, result.Unavailable,
            result.Priority, result.RunSummary, result.ReviewedTickers,
            Telegram = new { Sent = sent, Status = sent ? "sent" : "unconfirmed", Retry = false }
        };
    }
}
