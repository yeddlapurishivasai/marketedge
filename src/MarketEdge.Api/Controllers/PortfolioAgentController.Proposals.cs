using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Controllers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ManualPreviewSaveRequest(string? SnapshotId, IReadOnlyList<string>? Tickers, PortfolioSelectionRequest? Selection);

public sealed partial class PortfolioAgentController
{
    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("preview/save")]
    [RequestSizeLimit(256_000)]
    public Task<SavedWatchlistProposal> SavePreview(Guid id, ManualPreviewSaveRequest request, CancellationToken ct) =>
        service.SaveWatchlistPreviewAsync(ManualPreviewActor(), id, new(request.SnapshotId, request.Tickers, request.Selection), context, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("preview/{proposalId:guid}/add")]
    [RequestSizeLimit(1024)]
    public Task<WatchlistPromotionReceipt> ApprovePreview(Guid id, Guid proposalId, ApproveWatchPicks request, CancellationToken ct) =>
        service.ApproveWatchlistPreviewAsync(ManualPreviewActor(), id, proposalId, request, context, ct);
}
