using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/india/options/technicals")]
[ServiceFilter(typeof(OptionsExceptionFilter))]
public sealed class IndexTechnicalsController(IndexTechnicalsService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string indexCode = "NIFTY50",
        [FromQuery] string range = "all", [FromQuery] DateTimeOffset? knownAt = null,
        CancellationToken ct = default) =>
        Ok(await service.GetAsync(indexCode, range, ct, knownAt));
}
