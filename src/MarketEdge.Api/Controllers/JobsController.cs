using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MarketEdge.Api.Controllers;

[ApiController]
public class JobsController : ControllerBase
{
    private readonly IJobService _jobService;
    public JobsController(IJobService jobService)
    {
        _jobService = jobService;
    }

    private void LimitDetails(JobRunDto run)
    {
        if (HttpContext?.Items[typeof(PortfolioActor)] is not PortfolioActor { Viewer: true }) return;
        run.Parameters = null;
        run.Metrics = null;
        run.ErrorMessage = null;
        foreach (var stage in run.Stages ?? []) stage.Detail = null;
    }

    // ── Job Runs (generic, all job types) ──

    [HttpGet("api/jobs")]
    public async Task<IActionResult> GetRuns(
        [FromQuery] string? market = null,
        [FromQuery] string? jobType = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        var runs = await _jobService.GetRunsAsync(market, jobType, page, pageSize);
        runs.ForEach(LimitDetails);
        return Ok(runs);
    }

    [HttpGet("api/jobs/{id}")]
    public async Task<IActionResult> GetRun(int id)
    {
        var run = await _jobService.GetRunByIdAsync(id);
        if (run != null) LimitDetails(run);
        return run == null ? NotFound() : Ok(run);
    }

    [HttpPost("api/jobs/{id}/cancel")]
    public async Task<IActionResult> CancelRun(int id)
    {
        var cancelled = await _jobService.CancelRunAsync(id);
        if (!cancelled) return NotFound("Run not found or already finished");
        return Ok(new { cancelled = true });
    }

    // ── Stage 2 Analysis ──

    [HttpGet("api/{market}/analysis/schedule")]
    public async Task<IActionResult> GetStage2Schedule(string market)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");
        return Ok(await _jobService.GetStage2ScheduleAsync(market));
    }

    [HttpPut("api/{market}/analysis/schedule")]
    public async Task<IActionResult> UpdateStage2Schedule(string market, [FromBody] UpdateJobScheduleRequest request)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");
        return Ok(await _jobService.UpdateStage2ScheduleAsync(market, request));
    }

    [HttpPost("api/{market}/analysis/trigger")]
    public async Task<IActionResult> TriggerAnalysis(
        string market,
        [FromBody] TriggerAnalysisRequest? request = null)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");

        int runId;
        try
        {
            runId = await _jobService.TriggerStageAnalysisAsync(market, request);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        return Ok(new { runId });
    }

    [HttpGet("api/{market}/analysis/summary")]
    public async Task<IActionResult> GetSummary(string market)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");

        var summary = await _jobService.GetLatestStage2SummaryAsync(market);
        return summary == null ? NotFound("No completed analysis runs found") : Ok(summary);
    }

    [HttpGet("api/{market}/analysis/runs/{runId}/stocks")]
    public async Task<IActionResult> GetStage2Stocks(
        string market,
        int runId,
        [FromQuery] string? classification = null,
        [FromQuery] int? sectorId = null,
        [FromQuery] bool fnoOnly = false,
        [FromQuery] string? squeeze = null,
        [FromQuery] decimal? minMarketCap = null)
    {
        var stocks = await _jobService.GetStage2StocksAsync(runId, classification, sectorId, fnoOnly, squeeze, minMarketCap);
        return Ok(stocks);
    }

    [HttpGet("api/{market}/analysis/runs/{runId}/sector-rotation")]
    public async Task<IActionResult> GetSectorRotation(string market, int runId)
    {
        var rotation = await _jobService.GetSectorRotationAsync(runId);
        return Ok(rotation);
    }

    [HttpGet("api/{market}/analysis/history")]
    public async Task<IActionResult> GetHistory(string market, [FromQuery] int maxRuns = 10)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");

        var history = await _jobService.GetStage2HistoryAsync(market, maxRuns);
        return Ok(history);
    }

    [HttpGet("api/{market}/analysis/rotation-history")]
    public async Task<IActionResult> GetRotationHistory(string market, [FromQuery] int maxRuns = 12)
    {
        if (market != "india" && market != "us")
            return BadRequest("Market must be 'india' or 'us'");

        var history = await _jobService.GetSectorRotationHistoryAsync(market, maxRuns);
        return Ok(history);
    }
}
