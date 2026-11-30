using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfoliosController
{
    [HttpGet("{id:guid}/calendar"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<PortfolioCalendarStatus> CalendarSettings(Guid id, CancellationToken ct) =>
        service.ReadCalendarSettingsAsync(ScheduleOwner(), id, ct);

    [HttpPost("{id:guid}/calendar/extend"), RequestSizeLimit(256)]
    public Task<PortfolioCalendarExtension> ExtendCalendar(Guid id, ExtendPortfolioCalendar request,
        [FromServices] IOfficialExchangeCalendar official, CancellationToken ct) =>
        service.ExtendCalendarAsync(ScheduleOwner(), id, request, official, ct);

    [HttpGet("{id:guid}/schedule")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<SwingScheduleView> Schedule(Guid id, CancellationToken ct) => service.GetSwingScheduleAsync(ScheduleOwner(), id, null, ct);

    [HttpPut("{id:guid}/schedule"), RequestSizeLimit(1024)]
    public Task<SwingScheduleView> SetSchedule(Guid id, SetSwingSchedule request, CancellationToken ct) =>
        service.SetSwingScheduleAsync(ScheduleOwner(), id, request, ct);

    private PortfolioActor ScheduleOwner()
    {
        if (!auth.Enabled || User.Identity?.IsAuthenticated != true)
            throw new PortfolioError(401, "A signed-in portfolio owner is required for scheduling.");
        return Owner();
    }
}

public sealed partial class PortfolioAgentController
{
    [Authorize(Policy = PortfolioIdentity.Planning), HttpGet("claw-schedule")]
    public Task<object> ClawScheduleStatus(Guid id, CancellationToken ct) => service.EmbeddedScheduleAsync(Actor(), id, ct);

    private static string EmbeddedLane(string lane) => lane switch {
        "watchlist" => "plan", "paper" => "execute", _ => throw new PortfolioError(404, "Unknown schedule lane.")
    };

    [Authorize(Policy = PortfolioIdentity.Planning), HttpPost("claw-schedule/{lane}/claim"), RequestSizeLimit(256)]
    public Task<SwingClaimResponse> ClawScheduleClaim(Guid id, string lane, ClaimSwingSchedule request, CancellationToken ct) =>
        service.ClaimSwingJobAsync(Actor(), id, EmbeddedLane(lane), request, ct, embedded: true);

    [Authorize(Policy = PortfolioIdentity.Planning), HttpPost("claw-schedule/{lane}/finish"), RequestSizeLimit(512)]
    public Task ClawScheduleFinish(Guid id, string lane, FinishSwingSchedule request, CancellationToken ct) =>
        service.FinishSwingJobAsync(Actor(), id, EmbeddedLane(lane), request, ct, embedded: true);

    [Authorize(Policy = PortfolioIdentity.Planning), HttpGet("schedule/planner")]
    public Task<SwingScheduleView> PlannerSchedule(Guid id, CancellationToken ct) =>
        service.GetSwingScheduleAsync(Actor(), id, "plan", ct);

    [Authorize(Policy = PortfolioIdentity.Execution), HttpGet("schedule/executor")]
    public Task<SwingScheduleView> ExecutorSchedule(Guid id, CancellationToken ct) =>
        service.GetSwingScheduleAsync(Actor(), id, "execute", ct);

    [Authorize(Policy = PortfolioIdentity.Planning), HttpPost("schedule/planner/claim"), RequestSizeLimit(256)]
    public Task<SwingClaimResponse> ClaimPlanner(Guid id, ClaimSwingSchedule request, CancellationToken ct) =>
        service.ClaimSwingJobAsync(Actor(), id, "plan", request, ct);

    [Authorize(Policy = PortfolioIdentity.Execution), HttpPost("schedule/executor/claim"), RequestSizeLimit(256)]
    public Task<SwingClaimResponse> ClaimExecutor(Guid id, ClaimSwingSchedule request, CancellationToken ct) =>
        service.ClaimSwingJobAsync(Actor(), id, "execute", request, ct);

    [Authorize(Policy = PortfolioIdentity.Planning), HttpPost("schedule/planner/finish"), RequestSizeLimit(512)]
    public Task FinishPlanner(Guid id, FinishSwingSchedule request, CancellationToken ct) =>
        service.FinishSwingJobAsync(Actor(), id, "plan", request, ct);

    [Authorize(Policy = PortfolioIdentity.Execution), HttpPost("schedule/executor/finish"), RequestSizeLimit(512)]
    public Task FinishExecutor(Guid id, FinishSwingSchedule request, CancellationToken ct) =>
        service.FinishSwingJobAsync(Actor(), id, "execute", request, ct);
}
