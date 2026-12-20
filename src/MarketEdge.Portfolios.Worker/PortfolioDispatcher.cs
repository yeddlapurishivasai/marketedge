using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Portfolios.Worker;

internal sealed class PortfolioDispatcher(IServiceScopeFactory scopes,
    ILogger<PortfolioDispatcher> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
    {
        return Task.WhenAll(
            RunLane<PortfolioJobs, PortfolioWork>("daily", 5, (jobs, token) => jobs.DiscoverAsync(false, token),
                (jobs, work, token) => jobs.RunAsync(work, false, token), ct),
            RunLane<PortfolioJobs, PortfolioWork>("watchlist", 15, (jobs, token) => jobs.DiscoverAsync(true, token),
                (jobs, work, token) => jobs.RunAsync(work, true, token), ct),
            RunLane<PortfolioNotifications, Guid>("telegram", 2, (sender, token) => sender.PendingAsync(token),
                (sender, id, token) => sender.DeliverAsync(id, token), ct));
    }

    private async Task RunLane<TService, TItem>(string name, int interval,
        Func<TService, CancellationToken, Task<TItem[]>> discover, Func<TService, TItem, CancellationToken, Task> run,
        CancellationToken ct) where TService : notnull
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, Environment.ProcessorCount), CancellationToken = ct };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval));
        do
        {
            try
            {
                await using var scan = scopes.CreateAsyncScope();
                var items = await discover(scan.ServiceProvider.GetRequiredService<TService>(), ct);
                await Parallel.ForEachAsync(items, options, async (item, token) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    try { await run(scope.ServiceProvider.GetRequiredService<TService>(), item, token); }
                    catch (Exception ex) when (!token.IsCancellationRequested && IsJobFailure(ex))
                    {
                        log.LogError("Isolated {Lane} job failure for {Item}: {Error}", name, item, ex.GetType().Name);
                    }
                });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsJobFailure(ex))
            {
                log.LogError("Unable to poll portfolio {Lane} jobs: {Error}", name, ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static bool IsJobFailure(Exception ex) => ex is PortfolioError or DbUpdateException or
        System.Data.Common.DbException or InvalidOperationException or TimeoutException or HttpRequestException or
        OperationCanceledException or System.Text.Json.JsonException or ArgumentException or OverflowException;
}
