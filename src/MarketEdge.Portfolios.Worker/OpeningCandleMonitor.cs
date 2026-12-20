using MarketEdge.Api.Services;

namespace MarketEdge.Portfolios.Worker;

internal sealed class OpeningCandleMonitor(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<OpeningCandleMonitor> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(ObserveAsync("india", ct), ObserveAsync("us", ct));

    private async Task ObserveAsync(string market, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        DateOnly? confirmed = null;
        var recover = true;
        do
        {
            var now = clock.GetUtcNow();
            var today = PortfolioService.ExchangeDay(market, now);
            if (confirmed == today) continue;
            await using var scope = scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<PortfolioService>();
            var prices = scope.ServiceProvider.GetRequiredService<IManualYahooCandle>();
            // Recover recent missed opens on restart, never replay missed trades.
            for (var day = recover ? today.AddDays(-10) : today; day <= today; day = day.AddDays(1))
            {
                try
                {
                    if (await service.ObserveOpeningAsync(market, day, prices, ct))
                    {
                        if (day == today) confirmed = day;
                        log.LogInformation("Confirmed {Market} opening candle for {Day}.", market, day);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && PortfolioDispatcher.IsJobFailure(ex))
                {
                    log.LogWarning("Unable to verify {Market} opening candle for {Day}: {Error}.",
                        market, day, ex.GetType().Name);
                }
            }
            recover = false;
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
