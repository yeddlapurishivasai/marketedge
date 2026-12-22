using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

public sealed partial class PortfoliosController
{
    [HttpGet("{id:guid}/scalping")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<ScalpDashboard> Scalping(Guid id, CancellationToken ct) =>
        service.ScalpingAsync(ScheduleOwner(), id, ct);

    [HttpPut("{id:guid}/scalping")]
    public Task<ScalpDashboard> ConfigureScalping(Guid id, ScalpSettings request, CancellationToken ct) =>
        service.ConfigureScalpingAsync(ScheduleOwner(), id, request, ct);

    [HttpPost("{id:guid}/scalping/start")]
    public Task<ScalpDashboard> StartScalping(Guid id, AutomationCommand command, CancellationToken ct) =>
        service.ScalpControlAsync(ScheduleOwner(), id, command.Version, ScalpControl.Start, ct);

    [HttpPost("{id:guid}/scalping/pause")]
    public Task<ScalpDashboard> PauseScalping(Guid id, AutomationCommand command, CancellationToken ct) =>
        service.ScalpControlAsync(ScheduleOwner(), id, command.Version, ScalpControl.Pause, ct);

    [HttpPost("{id:guid}/scalping/stop")]
    public Task<ScalpDashboard> StopScalping(Guid id, AutomationCommand command, CancellationToken ct) =>
        service.ScalpControlAsync(ScheduleOwner(), id, command.Version, ScalpControl.Stop, ct);

    [HttpPost("{id:guid}/scalping/restart")]
    public Task<ScalpDashboard> RestartScalping(Guid id, AutomationCommand command, CancellationToken ct) =>
        service.ScalpControlAsync(ScheduleOwner(), id, command.Version, ScalpControl.Restart, ct);

    [HttpGet("{id:guid}/scalping/runs/{runId:guid}")]
    public Task<ScalpRunView> ScalpRun(Guid id, Guid runId, CancellationToken ct) =>
        service.ScalpRunAsync(ScheduleOwner(), id, runId, false, ct);

    [HttpGet("{id:guid}/simulations")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<ScalpRunSummary[]> Simulations(Guid id, CancellationToken ct) =>
        service.SimulationsAsync(ScheduleOwner(), id, ct);

    [HttpPost("{id:guid}/simulations")]
    public async Task<object> Simulate(Guid id, SimulationRequest request, CancellationToken ct) =>
        new { id = await service.SimulateAsync(ScheduleOwner(), id, request, ct) };

    [HttpGet("{id:guid}/simulations/{runId:guid}")]
    public Task<ScalpRunView> Simulation(Guid id, Guid runId, CancellationToken ct) =>
        service.ScalpRunAsync(ScheduleOwner(), id, runId, true, ct);
}
