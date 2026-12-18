using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/india/options/fundamentals")]
[ServiceFilter(typeof(OptionsExceptionFilter))]
public sealed class IndexFundamentalsController(IndexFundamentalsService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string indexCode = "NIFTY50",
        [FromQuery] DateOnly? quarterEnd = null, CancellationToken ct = default) =>
        Ok(await service.GetAsync(indexCode, quarterEnd, ct));
}
