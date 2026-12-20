using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using Microsoft.AspNetCore.DataProtection;

namespace MarketEdge.Portfolios.Worker;

internal sealed class ScalpingDispatcher(IServiceScopeFactory scopes, ILogger<ScalpingDispatcher> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(Poll(false, ct), Poll(true, ct));

    private async Task Poll(bool simulation, CancellationToken ct)
    {
        var active = new Dictionary<Guid, Task>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                foreach (var id in active.Keys.ToArray())
                {
                    if (!active[id].IsCompleted) continue;
                    await active[id];
                    active.Remove(id);
                }
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var portfolios = scope.ServiceProvider.GetRequiredService<PortfolioService>();
                    foreach (var work in await portfolios.DiscoverScalpsAsync(simulation, ct))
                    {
                        if (simulation && active.Count >= 2) break;
                        if (!active.ContainsKey(work.PortfolioId)) active.Add(work.PortfolioId, Run(work, ct));
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && PortfolioDispatcher.IsJobFailure(ex))
                {
                    log.LogError("Scalping discovery failed: {Failure}", ex.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        finally { await Task.WhenAll(active.Values); }
    }

    private async Task Run(ScalpWork work, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            await services.GetRequiredService<PortfolioService>().RunScalpAsync(work,
                services.GetRequiredService<IScalpFeed>(), services.GetRequiredService<IDataProtectionProvider>(),
                services.GetRequiredService<IHttpClientFactory>(), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && PortfolioDispatcher.IsJobFailure(ex))
        {
            log.LogError("Scalping job {Portfolio} failed: {Failure}", work.PortfolioId, ex.GetType().Name);
        }
    }
}
