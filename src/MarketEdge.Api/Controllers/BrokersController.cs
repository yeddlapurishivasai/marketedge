using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MarketEdge.Api.Controllers;

[ApiController]
[Route("api/india/brokers")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(8192)]
[ServiceFilter(typeof(BrokerExceptionFilter))]
public sealed class BrokersController(BrokerSessions sessions, BrokerLoginClient login, AuthOptions auth,
    IConfiguration config, IDataProtectionProvider protection, TimeProvider clock, ILogger<BrokersController> logger) : ControllerBase
{
    private const string CallbackPath = "/api/india/brokers/zerodha/callback";
    private const string Page = "/india/brokers";
    private readonly IDataProtector _challenge = protection.CreateProtector("MarketEdge.Broker.KiteLogin.v1");

    private PortfolioActor Owner()
    {
        if (!auth.Enabled || User.Identity?.IsAuthenticated != true) throw new PortfolioError(401, "MarketEdge sign-in required.");
        if (!PortfolioIdentity.HasScope(User, "access_as_user") || User.HasClaim("idtyp", "app"))
            throw new PortfolioError(403, "Broker accounts require a signed-in user.");
        return PortfolioIdentity.Actor(User);
    }

    private Uri? CallbackUri => Uri.TryCreate(config["Brokers:KiteRedirectUrl"], UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp && url.IsLoopback) &&
        url.AbsolutePath == CallbackPath && url.UserInfo == "" && url.Query == "" && url.Fragment == "" ? url : null;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var accounts = await sessions.ListAsync(Owner(), ct);
        var policy = HttpContext.RequestServices.GetRequiredService<LiveTrading>();
        var orderAccount = accounts.SingleOrDefault(a => a.Broker == "sahi" && policy.Verified(a.Broker, a.Id));
        return Ok(new { accounts, kiteRedirectUrl = CallbackUri?.AbsoluteUri, sahiOrderAccountId = orderAccount?.Id });
    }

    [HttpPost]
    public Task<BrokerAccountView> Add(BrokerSetup setup, CancellationToken ct) =>
        sessions.ConfigureAsync(Owner(), null, setup, ct);

    [HttpPut("{id:guid}")]
    public Task<BrokerAccountView> Update(Guid id, BrokerSetup setup, CancellationToken ct) =>
        sessions.ConfigureAsync(Owner(), id, setup, ct);

    [HttpPut("{id:guid}/data-default")]
    public async Task<IActionResult> Select(Guid id, CancellationToken ct)
    {
        await sessions.SetDefaultAsync(Owner(), id, ct);
        return NoContent();
    }

    [HttpDelete("{id:guid}/session")]
    public async Task<IActionResult> Disconnect(Guid id, CancellationToken ct)
    {
        await sessions.DisconnectAsync(Owner(), id, false, ct);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        await sessions.DisconnectAsync(Owner(), id, true, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/login")]
    public async Task<IActionResult> Login(Guid id, BrokerLogin request, CancellationToken ct)
    {
        var account = await sessions.GetAsync(Owner(), id, ct);
        var keys = sessions.Keys(account);
        if (account.Broker == "sahi")
        {
            if (request.AllowOrders && !HttpContext.RequestServices.GetRequiredService<LiveTrading>().Verified("sahi", id))
                throw new PortfolioError(403, "Sahi trading is not configured for this account.");
            var verified = await login.SahiAsync(keys, account.UsesTotp, request.Code, ct, request.AllowOrders);
            await sessions.ConnectAsync(account, verified, ct);
            return Ok(new { connected = true });
        }
        if (account.Broker != "zerodha" || CallbackUri is not { } callback)
            throw new PortfolioError(503, "Configure Brokers:KiteRedirectUrl on the server.");
        await sessions.AdvanceAsync(account, ct);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = new KiteChallenge(account.TenantId, account.OwnerId, id, account.Version, state, clock.GetUtcNow().AddMinutes(10));
        Response.Cookies.Append("broker-" + state, _challenge.Protect(JsonSerializer.Serialize(challenge)), new CookieOptions
        {
            Path = CallbackPath, HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = callback.Scheme == "https",
            MaxAge = TimeSpan.FromMinutes(10), IsEssential = true
        });
        return Ok(new { loginUrl = $"https://kite.zerodha.com/connect/login?v=3&api_key={Uri.EscapeDataString(keys.KeyId)}&redirect_params=state%3D{state}" });
    }

    [AllowAnonymous]
    [HttpGet("zerodha/callback")]
    public async Task<IActionResult> Callback([FromQuery] string? state, [FromQuery(Name = "request_token")] string? token, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!auth.Enabled || CallbackUri is null || state is not { Length: 64 } || !state.All(Uri.IsHexDigit) ||
            Request.Cookies["broker-" + state] is not { } cookie) return Redirect(Page + "?login=failed");
        Response.Cookies.Delete("broker-" + state, new CookieOptions { Path = CallbackPath });
        try
        {
            var value = JsonSerializer.Deserialize<KiteChallenge>(_challenge.Unprotect(cookie));
            if (value is null || value.State != state || value.Until <= clock.GetUtcNow()) return Redirect(Page + "?login=failed");
            if (await sessions.MemberRoleAsync(MarketEdgeAccess.From(config), value.TenantId, value.OwnerId, ct)
                is not ("Admin" or "User")) return Redirect(Page + "?login=failed");
            var a = await sessions.GetAsync(new(value.TenantId, value.OwnerId), value.AccountId, ct);
            if (a.Broker != "zerodha" || value.Version != a.Version) return Redirect(Page + "?login=failed");
            // Consume the challenge atomically before the exchange, even on broker cancellation.
            await sessions.AdvanceAsync(a, ct);
            if (string.IsNullOrWhiteSpace(token) || token.Length > 1000) return Redirect(Page + "?login=failed");
            await sessions.ConnectAsync(a, await login.KiteAsync(sessions.Keys(a), token, ct), ct);
            return Redirect(Page + "?login=connected");
        }
        catch (Exception ex) when (BrokerExceptionFilter.Known(ex) && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Kite callback rejected ({Reason})", ex.GetType().Name);
            return Redirect(Page + (ex is PortfolioError { Status: 409 } ? "?login=conflict" : "?login=failed"));
        }
    }
}

public sealed class BrokerExceptionFilter(ILogger<BrokerExceptionFilter> logger) : IExceptionFilter
{
    internal static bool Known(Exception ex) => ex is PortfolioError or CryptographicException or JsonException or
        HttpRequestException or OperationCanceledException or System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException;

    public void OnException(ExceptionContext context)
    {
        var ex = context.Exception;
        if (!Known(ex) || context.HttpContext.RequestAborted.IsCancellationRequested) return;
        var (status, message) = ex switch
        {
            PortfolioError e => (e.Status, e.Message),
            CryptographicException => (503, "Broker credentials cannot be opened. Check the server key ring."),
            JsonException => (502, "Invalid broker response."),
            _ => (503, "Broker service unavailable. Retry later.")
        };
        if (status >= 500) logger.LogError("Broker request failed ({Reason})", ex.GetType().Name);
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = message }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
