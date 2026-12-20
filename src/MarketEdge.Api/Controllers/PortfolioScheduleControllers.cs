using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfoliosController
{
    [HttpGet("monitor")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<PortfolioMonitor> Monitor([FromQuery] string market, CancellationToken ct) =>
        service.MonitorAsync(ScheduleOwner(), market, ct);

    [HttpGet("{id:guid}/schedule")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<AutomationView> Schedule(Guid id, CancellationToken ct) => service.AutomationAsync(ScheduleOwner(), id, ct);

    [HttpPut("{id:guid}/schedule")]
    public Task<AutomationView> SetSchedule(Guid id, AutomationSettings request, CancellationToken ct) =>
        service.SaveAutomationAsync(ScheduleOwner(), id, request, ct);

    [HttpPost("{id:guid}/daily/start")]
    public Task<AutomationView> StartToday(Guid id, AutomationCommand request, CancellationToken ct) =>
        service.DailyAsync(ScheduleOwner(), id, request, true, ct);

    [HttpPost("{id:guid}/daily/stop")]
    public Task<AutomationView> StopToday(Guid id, AutomationCommand request, CancellationToken ct) =>
        service.DailyAsync(ScheduleOwner(), id, request, false, ct);

    [HttpPost("{id:guid}/watchlist/run")]
    public Task<ReviewRequestResult> RunWatchlist(Guid id, ReviewCommand request, CancellationToken ct) =>
        service.QueueReviewAsync(ScheduleOwner(), id, request, ct);

    [HttpGet("{id:guid}/watchlist/runs")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<NightlyRunPage> NightlyRuns(Guid id, [FromQuery] string? before, CancellationToken ct) =>
        service.NightlyRunsAsync(ScheduleOwner(), id, before, ct);

    [HttpPost("{id:guid}/watchlist/{jobId:guid}/stop")]
    public Task<ReviewRequestResult> StopWatchlist(Guid id, Guid jobId, CancellationToken ct) =>
        service.StopReviewAsync(ScheduleOwner(), id, jobId, ct);

    private PortfolioActor ScheduleOwner()
    {
        if (!auth.Enabled || User.Identity?.IsAuthenticated != true)
            throw new PortfolioError(401, "A signed-in portfolio owner is required for scheduling.");
        return Owner();
    }
}
