using MarketEdge.Api.Authentication;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/india/options/chain")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ServiceFilter(typeof(OptionsExceptionFilter))]
public sealed class OptionChainController(OptionChainService service, AuthOptions auth) : ControllerBase
{
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromQuery] string indexCode, CancellationToken ct) =>
        Ok(await service.RefreshAsync(OptionsIdentity.UserKey(User, auth), indexCode, ct));
}
