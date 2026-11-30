using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Controllers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ManualPreviewBudgetRequest(string SnapshotId, DateOnly TargetSession);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ManualPreviewFinalistsRequest(string SnapshotId, IReadOnlyList<string> Tickers);

public sealed partial class PortfolioAgentController
{
    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("screen")]
    public Task<object> Screen(Guid id, CancellationToken ct, [FromQuery] DateOnly? scheduledSession = null) =>
        service.PlanningScreenAsync(Actor(), id, context, ct, scheduledSession);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("finalists")]
    [RequestSizeLimit(4096)]
    public Task<object> Finalists(Guid id, PlanningFinalistsRequest request, CancellationToken ct,
        [FromQuery] DateOnly? scheduledSession = null) =>
        service.PlanningFinalistsAsync(Actor(), id, request, context, ct, scheduledSession);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("finalists/submit")]
    [RequestSizeLimit(256_000)]
    public Task<PortfolioPlanResult> SubmitFinalists(Guid id, PlanningFinalistSelectionRequest request,
        CancellationToken ct, [FromQuery] DateOnly? scheduledSession = null) =>
        service.SubmitFinalistsAsync(Actor(), id, request, context, ct, scheduledSession);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("preview/screen")]
    public Task<object> PreviewScreen(Guid id, CancellationToken ct) =>
        service.PreviewScreenAsync(ManualPreviewActor(), id, context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("preview/reserve")]
    [RequestSizeLimit(1024)]
    public Task<WatchlistBudgetPermit> PreviewReserve(Guid id, ManualPreviewBudgetRequest request, CancellationToken ct) =>
        service.ReservePreviewBudgetAsync(ManualPreviewActor(), id, new(request.SnapshotId, request.TargetSession), context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("preview/finalists")]
    [RequestSizeLimit(4096)]
    public Task<object> PreviewFinalists(Guid id, ManualPreviewFinalistsRequest request, CancellationToken ct) =>
        service.PreviewFinalistsAsync(ManualPreviewActor(), id, new(request.SnapshotId, request.Tickers), context, ct);

    private PortfolioActor ManualPreviewActor()
    {
        var actor = Actor();
        if (Request.Query.ContainsKey("scheduledSession")) throw new PortfolioError(400, "Preview is manual only; omit scheduledSession.");
        return actor;
    }
}
