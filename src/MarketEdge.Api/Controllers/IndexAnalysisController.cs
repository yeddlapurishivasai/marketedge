using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/india/options/analysis")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ServiceFilter(typeof(OptionsExceptionFilter))]
public sealed class IndexAnalysisController(IndexAnalysisService analysis, IndexAnalysisHistory history,
    AuthOptions auth) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Run([FromBody] AnalysisRequest request, CancellationToken ct) =>
        Ok(await analysis.RunAsync(OptionsIdentity.UserKey(User, auth), request, ct));

    [HttpGet("history")]
    public async Task<IActionResult> History([FromQuery] string indexCode, [FromQuery] string slot, CancellationToken ct) =>
        Ok(new { items = await history.ListAsync(OptionsIdentity.UserKey(User, auth), indexCode, slot, ct) });
}
