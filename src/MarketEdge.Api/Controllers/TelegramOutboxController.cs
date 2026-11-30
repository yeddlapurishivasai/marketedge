using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/telegram/transport/outbox")]
[Authorize(Policy = PortfolioIdentity.TelegramTransport)]
[ServiceFilter(typeof(PortfolioExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(1024)]
public sealed class TelegramOutboxController(PortfolioService service, TelegramSettingsService settings,
    IConfiguration config, AuthOptions auth) : ControllerBase
{
    private TelegramOutboxLease Scope(Guid listener, int version) =>
        new(settings, TelegramAuthorization.Transport(User, config, auth), listener, version);

    [HttpPost("claim")]
    public async Task<ActionResult<TelegramDeliveryClaim>> Claim(TelegramOutboxClaimRequest request, CancellationToken ct) =>
        await service.ClaimTelegramDeliveryAsync(Scope(request.ListenerId, request.BotVersion), ct) is { } result
            ? Ok(result) : NoContent();

    [HttpPost("{id:guid}/begin")]
    public async Task<ActionResult<TelegramDeliverySend>> Begin(Guid id, TelegramOutboxBeginRequest request, CancellationToken ct) =>
        await service.BeginTelegramDeliveryAsync(Scope(request.ListenerId, request.BotVersion), id, new(request.LeaseId), ct) is { } result
            ? Ok(result) : NoContent();

    [HttpPost("{id:guid}/ack")]
    public async Task<IActionResult> Ack(Guid id, TelegramOutboxAckRequest request, CancellationToken ct)
    {
        await service.AckTelegramDeliveryAsync(Scope(request.ListenerId, request.BotVersion), id,
            new(request.LeaseId, request.Outcome, request.RetryAfterSeconds), ct);
        return NoContent();
    }
}
