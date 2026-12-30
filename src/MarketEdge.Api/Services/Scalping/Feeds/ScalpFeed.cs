using System.Data.Common;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.VisualBasic.FileIO;

namespace MarketEdge.Api.Services.Scalping;

public static class ScalpFeedRegistration
{
    public static IServiceCollection AddScalpFeeds(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpClient(nameof(ScalpFeed), c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
            c.MaxResponseContentBufferSize = 64 * 1024 * 1024;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MarketEdge/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(5), AutomaticDecompression = DecompressionMethods.All
        }).RemoveAllLoggers();
        services.AddKeyedSingleton<INiftyProvider, SahiFeed>("sahi");
        services.AddKeyedSingleton<INiftyProvider, KiteFeed>("zerodha");
        services.AddSingleton<IFeedSocketFactory, FeedSocketFactory>();
        return services.AddScoped<IScalpFeed, ScalpFeed>();
    }
}

internal sealed class ScalpFeed(IServiceScopeFactory scopes, IHttpClientFactory clients, IConfiguration config,
    IFeedSocketFactory sockets, TimeProvider clock, IMemoryCache cache) : IScalpFeed, IHistoricalOptionFeed
{
    internal static bool InvalidData(Exception e) => e is DbException or IOException or InvalidDataException or HttpRequestException
        or OperationCanceledException or ArgumentException or InvalidOperationException or FormatException
        or OverflowException or JsonException or KiteCandleException or MalformedLineException;

    private static void VerifyOwner(PortfolioActor owner)
    {
        if (owner.TenantId == Guid.Empty || owner.PrincipalId == Guid.Empty)
            throw new PortfolioError(403, "A portfolio owner is required.");
    }

    public async Task<MarketHistory> HistoryAsync(PortfolioActor owner, string market, Guid? accountId,
        DateOnly session, DateTimeOffset asOf, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        VerifyOwner(owner);
        if (market is not ("india" or "us") || market == "us" && accountId.HasValue)
            throw new PortfolioError(400, "Choose India with a data account or US without a broker.");
        var hours = FeedHours.For(market, session, config);
        var previous = FeedHours.Previous(market, session, config);
        var now = clock.GetUtcNow();
        var end = hours.CompletedThrough(asOf < now ? asOf : now);
        try
        {
            using var http = clients.CreateClient(nameof(ScalpFeed));
            http.MaxResponseContentBufferSize = 512 * 1024;
            if (market == "us") return await QqqHistory(http, previous, hours, end, ct);

            await using var scope = scopes.CreateAsyncScope();
            var account = await FeedAccount.OpenAsync(scope.ServiceProvider, owner, accountId, ct);
            var key = (account.CacheKey, previous.Open);
            if (!cache.TryGetValue(key, out decimal[]? seed) || seed is null)
            {
                // Five full sessions settle EMA40 before opening setups, within Sahi's 2500-bar limit.
                var days = new List<FeedHours> { previous };
                while (days.Count < 5 && days[^1].Open.Year >= 2025)
                    days.Add(FeedHours.Previous(market, PortfolioService.ExchangeDay(market, days[^1].Open), config));
                days.Reverse();
                var history = await account.HistoryAsync(http, days[0].Open, previous.Close, ct);
                seed = days.SelectMany(day => day.Seed(history.Where(b => b.Start >= day.Open && b.Start < day.Close).ToArray()))
                    .ToArray();
                cache.Set(key, seed, TimeSpan.FromHours(8));
            }
            var bars = end == hours.Open ? [] : await account.HistoryAsync(http, hours.Open, end, ct);
            hours.Verify(bars, end);
            await account.CheckAsync(ct);
            return new(hours.Open, hours.Close, [.. seed], bars, account.Source);
        }
        catch (Exception e) when (InvalidData(e))
        {
            ct.ThrowIfCancellationRequested();
            throw new PortfolioError(503, "Minute history could not be verified.");
        }
    }

    internal static bool QqqEnabled(IConfiguration? settings) =>
        AlpacaMinutes.Enabled(settings) || settings?.GetValue<bool>("Portfolios:AllowYahooFills") == true;

    private async Task<MarketHistory> QqqHistory(HttpClient http, FeedHours previous, FeedHours current,
        DateTimeOffset end, CancellationToken ct)
    {
        string? primaryIssue = null;
        if (AlpacaMinutes.Enabled(config))
        {
            try
            {
                return await AlpacaMinutes.FetchAsync(http, config, cache, previous, current, end, ct);
            }
            catch (Exception ex) when (ex is PortfolioError || InvalidData(ex))
            {
                ct.ThrowIfCancellationRequested();
                primaryIssue = ex switch
                {
                    PortfolioError error => error.Message,
                    OperationCanceledException => "Alpaca timed out",
                    HttpRequestException => "Alpaca unavailable",
                    _ => "Alpaca QQQ minutes invalid"
                };
            }
        }
        if (!config.GetValue<bool>("Portfolios:AllowYahooFills"))
            throw primaryIssue == null ? new PortfolioError(409, "No QQQ minute provider enabled.")
                : new PortfolioError(503, $"{primaryIssue}. Yahoo fallback disabled.");

        try
        {
            var history = await YahooMinutes.FetchAsync(http, previous, current, end, ct);
            return primaryIssue == null ? history : history with { Source = $"Yahoo fallback ({primaryIssue})" };
        }
        catch (Exception ex) when (ex is PortfolioError || InvalidData(ex))
        {
            ct.ThrowIfCancellationRequested();
            var reason = ex is PortfolioError error ? error.Message : "Yahoo QQQ minutes could not be verified.";
            throw new PortfolioError(503, primaryIssue == null ? reason : $"{primaryIssue}. {reason}");
        }
    }

    internal async Task<NiftyContracts> ContractsAsync(FeedAccount account, DateOnly day, CancellationToken ct)
    {
        var key = (account.CacheKey, day);
        if (!cache.TryGetValue(key, out NiftyContracts? master) || master is null)
        {
            using var http = clients.CreateClient(nameof(ScalpFeed));
            master = await account.MasterAsync(http, day, ct);
            cache.Set(key, master, TimeSpan.FromHours(8));
        }
        return master;
    }

    public async Task<OptionHistory> ReadOptionAsync(PortfolioActor owner, Guid accountId, Guid version,
        DateOnly session, decimal entrySpot, string right, CancellationToken ct)
    {
        VerifyOwner(owner);
        var hours = FeedHours.For("india", session, config);
        var now = clock.GetUtcNow();
        if (now < hours.Close || entrySpot <= 0 || right is not ("CE" or "PE"))
            throw new PortfolioError(400, "Choose a completed NIFTY session and a valid option.");
        var today = PortfolioService.ExchangeDay("india", now);
        var expiry = FeedHours.NiftyExpiry(session, config);
        if (expiry < today)
            throw new PortfolioError(409, $"Expired NIFTY contract ({expiry:yyyy-MM-dd}); no archived instrument ID.");
        var stage = "data account";
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var account = await FeedAccount.OpenAsync(scope.ServiceProvider, owner, null, ct);
            if (account.Id != accountId || account.Version != version)
                throw new PortfolioError(409, "Default data account changed during simulation.");
            stage = "instrument master";
            var master = await ContractsAsync(account, today, ct);
            var contract = master.HistoricalAtm(expiry, entrySpot, right);
            var key = (account.CacheKey, session, contract);
            if (!cache.TryGetValue(key, out OptionHistory? history) || history == null)
            {
                stage = "option history";
                using var http = clients.CreateClient(nameof(ScalpFeed));
                http.MaxResponseContentBufferSize = 512 * 1024;
                var bars = await account.HistoryAsync(http, hours.Open, hours.Close, ct,
                    master.HeldId(contract) ?? throw new InvalidDataException());
                stage = "option prices";
                var minutes = new Dictionary<DateTimeOffset, MinuteBar>();
                foreach (var bar in bars)
                {
                    if (bar.Start < hours.Open || bar.Start >= hours.Close || bar.Start.UtcTicks % TimeSpan.TicksPerMinute != 0 ||
                        bar.Low <= 0 || bar.Low > Math.Min(bar.Open, bar.Close) || bar.High < Math.Max(bar.Open, bar.Close) ||
                        bar.Open % contract.TickSize != 0 || bar.Close % contract.TickSize != 0 || !minutes.TryAdd(bar.Start, bar))
                        throw new InvalidDataException();
                }
                history = new(contract, minutes);
                cache.Set(key, history, TimeSpan.FromMinutes(30));
            }
            await account.CheckAsync(ct);
            return history;
        }
        catch (Exception ex) when (InvalidData(ex))
        {
            ct.ThrowIfCancellationRequested();
            throw new PortfolioError(503, $"Unable to verify historical NIFTY {stage} ({ex.GetType().Name}).");
        }
    }

    public async IAsyncEnumerable<SpotTick> StreamAsync(PortfolioActor owner, Guid accountId, DateOnly session,
        Func<OptionContract?> held, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        VerifyOwner(owner);
        var hours = FeedHours.For("india", session, config);
        if (clock.GetUtcNow() < hours.Open || clock.GetUtcNow() >= hours.Close)
            throw new PortfolioError(409, "NIFTY is outside the requested regular session.");

        // The stream can outlive many persistence operations; don't share the runner's DbContext.
        await using var scope = scopes.CreateAsyncScope();
        FeedAccount account;
        NiftyContracts contracts;
        try
        {
            account = await FeedAccount.OpenAsync(scope.ServiceProvider, owner, accountId, ct);
            contracts = await ContractsAsync(account, session, ct);
        }
        catch (Exception e) when (InvalidData(e))
        {
            ct.ThrowIfCancellationRequested();
            throw new PortfolioError(503, "NIFTY instrument data could not be verified.");
        }
        var stream = new NiftyStream(sockets, clock, account, contracts, hours, held);
        await foreach (var tick in stream.RunAsync(ct)) yield return tick;
    }
}

internal sealed class FeedAccount(BrokerSessions sessions, BrokerAccount account, Guid? selection,
    string key, string token, INiftyProvider provider)
{
    internal INiftyProvider Provider => provider;
    internal Guid Id => account.Id;
    internal Guid Version => account.Version;
    internal DateTimeOffset Expires => account.ExpiresAt!.Value;
    internal (Guid, Guid, Guid, Guid, string) CacheKey =>
        (account.TenantId, account.OwnerId, account.Id, account.Version, account.Broker);
    internal string Source => selection is null && account.BrokerUserId is { Length: > 4 } id
        ? $"{account.Broker} ***{id[^4..]}" : account.Broker;

    internal static async Task<FeedAccount> OpenAsync(IServiceProvider services, PortfolioActor owner,
        Guid? selection, CancellationToken ct)
    {
        var sessions = services.GetRequiredService<BrokerSessions>();
        var (account, key, token) = await sessions.DataAsync(owner, ct, selection);
        var provider = services.GetKeyedService<INiftyProvider>(account.Broker);
        if (provider is null || string.IsNullOrWhiteSpace(account.BrokerUserId) ||
            string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl) ||
            account.Broker == "zerodha" && (!KiteRead.CredentialPart(key) || !KiteRead.CredentialPart(token)))
            throw new PortfolioError(409, "Re-login to a supported data account.");
        return new(sessions, account, selection, key, token, provider);
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        try { await sessions.CheckAsync(account, ct, selection); }
        catch (DbException) { throw new PortfolioError(503, "Could not verify broker session."); }
    }

    internal async Task<PortfolioError> RejectAsync(CancellationToken ct)
    {
        try { return await sessions.RejectAsync(account, ct, selection); }
        catch (DbException) { throw new PortfolioError(503, "Could not update broker session."); }
    }

    internal Task<System.Net.WebSockets.WebSocket> ConnectAsync(IFeedSocketFactory sockets, CancellationToken ct) =>
        provider.ConnectAsync(sockets, key, token, ct);

    private async Task<byte[]> GetAsync(HttpClient http, string uri, bool authenticate, CancellationToken ct)
    {
        await CheckAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (authenticate) provider.Authorize(request, key, token);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsByteArrayAsync(ct);
        if (authenticate && (response.StatusCode == HttpStatusCode.Unauthorized ||
            response.StatusCode == HttpStatusCode.Forbidden && account.Broker == "zerodha" && IsTokenError(body)))
            throw await RejectAsync(ct);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new PortfolioError(403, "quote-permission-denied");
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new PortfolioError(429, "Market data rate limit reached.");
        response.EnsureSuccessStatusCode();
        await CheckAsync(ct);
        return body;
    }

    private static bool IsTokenError(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error_type", out var type) && type.ValueEquals("TokenException");
        }
        catch (JsonException) { return false; }
    }

    internal async Task<MinuteBar[]> HistoryAsync(HttpClient http, DateTimeOffset start, DateTimeOffset end,
        CancellationToken ct, long? instrumentId = null)
    {
        var id = instrumentId ?? provider.IndexId;
        var body = await GetAsync(http, provider.HistoryUrl(id, start, end), true, ct);
        using var doc = JsonDocument.Parse(body);
        return provider.ParseHistory(doc.RootElement, id);
    }

    internal async Task<NiftyContracts> MasterAsync(HttpClient http, DateOnly day, CancellationToken ct)
    {
        // Sahi's public daily file is on an assets host, never send a token there.
        var body = await GetAsync(http, provider.MasterUrl, account.Broker == "zerodha", ct);
        using var stream = new MemoryStream(body);
        return NiftyContracts.Read(stream, account.Broker, provider.IndexId, day, ct);
    }
}
