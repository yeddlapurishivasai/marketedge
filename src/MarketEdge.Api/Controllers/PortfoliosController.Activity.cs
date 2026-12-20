using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfoliosController
{
    [HttpGet("{id:guid}/activity")]
    public Task<PortfolioActivityPage> Activity(Guid id, CancellationToken ct,
        [FromQuery] DateOnly? before = null, [FromQuery] int days = 3) =>
        service.ReadActivityAsync(Owner(), id, before, days, ct);
}
