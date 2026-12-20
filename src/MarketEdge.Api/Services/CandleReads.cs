using Microsoft.Extensions.Caching.Memory;

namespace MarketEdge.Api.Services;

public sealed class CandleReads(IMemoryCache cache)
{
    private readonly object gate = new();
    private readonly SemaphoreSlim yahoo = new(4);

    internal async Task<decimal?> ReadAsync(string provider, Guid account, Guid version, string market, string ticker,
        DateTimeOffset end, Func<CancellationToken, Task<decimal?>> fetch, CancellationToken ct)
    {
        var key = (provider, account, version, market, ticker, end);
        Task<decimal?> task;
        lock (gate)
        {
            if (!cache.TryGetValue(key, out Task<decimal?>? existing) || existing == null || existing.IsFaulted || existing.IsCanceled)
            {
                var limit = provider == "yahoo" ? yahoo : cache.GetOrCreate((provider, account), entry =>
                {
                    entry.SlidingExpiration = TimeSpan.FromHours(1);
                    return new SemaphoreSlim(1);
                })!;
                task = FetchAsync(limit, fetch, ct);
                cache.Set(key, task, TimeSpan.FromMinutes(5));
            }
            else task = existing;
        }
        return await task.WaitAsync(ct);
    }

    private static async Task<decimal?> FetchAsync(SemaphoreSlim limit, Func<CancellationToken, Task<decimal?>> fetch, CancellationToken ct)
    {
        await limit.WaitAsync(ct);
        try { return await fetch(ct); }
        finally { limit.Release(); }
    }
}
