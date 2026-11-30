using MarketEdge.Api.Models;
using MarketEdge.Api.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfoliosController
{
    [HttpGet("{id:guid}/telegram/deliveries")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<TelegramDeliverySummary> TelegramDeliveries(Guid id, CancellationToken ct) =>
        service.TelegramDeliverySummaryAsync(TelegramAuthorization.Owner(User, config, auth), id, ct);

    [HttpPost("{id:guid}/telegram/test"), RequestSizeLimit(512)]
    public Task<TelegramTestReceipt> QueueTelegramTest(Guid id, TelegramTestRequest request, CancellationToken ct) =>
        service.QueueTelegramTestAsync(TelegramAuthorization.Owner(User, config, auth), id, request, ct);
}
