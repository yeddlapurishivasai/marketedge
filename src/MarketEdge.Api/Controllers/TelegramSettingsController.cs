using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
[ServiceFilter(typeof(PortfolioExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TelegramSettingsController(TelegramSettingsService settings, IConfiguration config, AuthOptions auth) : ControllerBase
{
    private PortfolioActor Owner() => TelegramAuthorization.Owner(User, config, auth);
    private PortfolioActor Transport() => TelegramAuthorization.Transport(User, config, auth);

    [HttpGet("api/portfolios/{id:guid}/telegram/settings")]
    public Task<TelegramSettingsView> Settings(Guid id, CancellationToken ct) => settings.GetAsync(Owner(), id, ct);

    [HttpPut("api/portfolios/{id:guid}/telegram/settings"), RequestSizeLimit(2048)]
    public Task<TelegramSettingsView> Save(Guid id, TelegramSettingsWrite request, CancellationToken ct) =>
        settings.PutAsync(Owner(), id, request, ct);

    [HttpPost("api/portfolios/{id:guid}/telegram/challenge"), RequestSizeLimit(512)]
    public Task<object> Challenge(Guid id, TelegramChallengeRequest request, CancellationToken ct) =>
        settings.ChallengeAsync(Owner(), id, request, ct);

    [HttpPost("api/portfolios/{id:guid}/telegram/outbound/test"), RequestSizeLimit(512)]
    public Task<TelegramTopicTestResult> TestOutbound(Guid id, TelegramOutboundTopic request,
        [FromServices] ITelegramTopicTestSender sender, CancellationToken ct) =>
        settings.TestOutboundAsync(Owner(), id, request, sender, ct);

    [HttpPut("api/portfolios/{id:guid}/telegram/outbound/topic"), RequestSizeLimit(768)]
    public async Task<IActionResult> ConfirmOutbound(Guid id, TelegramOutboundSave request, CancellationToken ct)
    {
        await settings.ConfirmOutboundAsync(Owner(), id, request, ct);
        return NoContent();
    }

    [HttpPost("api/portfolios/{id:guid}/telegram/outbound/topic/remove"), RequestSizeLimit(256)]
    public async Task<IActionResult> ClearOutbound(Guid id, TelegramTopicVersions request, CancellationToken ct)
    {
        await settings.ClearOutboundAsync(Owner(), id, request, ct);
        return NoContent();
    }

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("api/portfolios/{id:guid}/agent/telegram/inbox"), RequestSizeLimit(256)]
    public Task<object> Inbox(Guid id, ClawInboxRequest request, CancellationToken ct) =>
        settings.ReadClawInboxAsync(TelegramAuthorization.Planner(User,config,auth),id,request,config,ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("api/portfolios/{id:guid}/agent/telegram/reply"), RequestSizeLimit(20000)]
    public async Task<IActionResult> Reply(Guid id, ClawInboxReply request,[FromServices] ITelegramTopicTestSender sender,CancellationToken ct) {
        await settings.ReplyToClawInboxAsync(TelegramAuthorization.Planner(User,config,auth),id,request,config,sender,ct);
        return NoContent();
    }

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpPost("api/portfolios/{id:guid}/agent/telegram/watchlist"), RequestSizeLimit(2048)]
    public Task<TelegramWatchlistSent> SendWatchlist(Guid id, TelegramWatchlistRequest request,
        [FromServices] ITelegramTopicTestSender sender, CancellationToken ct) =>
        settings.SendWatchlistAsync(TelegramAuthorization.Planner(User, config, auth), id, request, config, sender, ct);

    [Authorize(Policy = PortfolioIdentity.Planning)]
    [HttpGet("api/portfolios/{id:guid}/agent/telegram/settings")]
    public Task<TelegramAgentSettings> AgentSettings(Guid id, CancellationToken ct) =>
        settings.AgentSettingsAsync(TelegramAuthorization.Planner(User, config, auth), id, ct);

    [Authorize(Policy = PortfolioIdentity.TelegramTransport)]
    [HttpPost("api/telegram/transport/session"), RequestSizeLimit(512)]
    public Task<TelegramTransportState> Session(TelegramSessionRequest request, CancellationToken ct) =>
        settings.SessionAsync(Transport(), request, ct);

    [Authorize(Policy = PortfolioIdentity.TelegramTransport)]
    [HttpPost("api/telegram/transport/heartbeat"), RequestSizeLimit(512)]
    public Task<TelegramTransportState> Heartbeat(TelegramHeartbeatRequest request, CancellationToken ct) =>
        settings.HeartbeatAsync(Transport(), request, ct);

    [Authorize(Policy = PortfolioIdentity.TelegramTransport)]
    [HttpPost("api/telegram/transport/verify"), RequestSizeLimit(1024)]
    public async Task<IActionResult> Verify(TelegramVerifyRequest request, CancellationToken ct)
    {
        await settings.VerifyAsync(Transport(), request, ct);
        return NoContent();
    }
}
