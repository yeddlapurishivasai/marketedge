using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace MarketEdge.Api.Services.Scalping;

internal interface INiftyProvider
{
    long IndexId { get; }
    bool DiscardInitialSnapshot { get; }
    string MasterUrl { get; }
    void Authorize(HttpRequestMessage request, string key, string token);
    string HistoryUrl(long instrumentId, DateTimeOffset open, DateTimeOffset end);
    MinuteBar[] ParseHistory(JsonElement root, long instrumentId);
    Task<WebSocket> ConnectAsync(IFeedSocketFactory sockets, string key, string token, CancellationToken ct);
    Task SubscribeAsync(WebSocket socket, long[] ids, CancellationToken ct);
    FeedPacket[] Decode(ArraySegment<byte> message, WebSocketMessageType type);
}

internal interface IFeedSocketFactory
{
    Task<WebSocket> ConnectAsync(Uri uri, string? bearer, CancellationToken ct);
}

internal sealed class FeedSocketFactory : IFeedSocketFactory, IDisposable
{
    // Kite requires credentials on the upgrade URI. No redirects, activity propagation or HTTP client logging.
    private readonly HttpMessageInvoker transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    });

    public async Task<WebSocket> ConnectAsync(Uri uri, string? bearer, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (bearer is not null) socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
        try
        {
            await socket.ConnectAsync(uri, transport, ct);
            return socket;
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            throw new KiteCandleException(KiteCandleException.ReloginRequired);
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            throw new PortfolioError(403, "quote-permission-denied");
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new PortfolioError(429, "Market data connection limit reached.");
        }
        finally
        {
            if (socket.State != WebSocketState.Open) socket.Dispose();
        }
    }

    public void Dispose() => transport.Dispose();
}

internal sealed class NiftyStream(IFeedSocketFactory sockets, TimeProvider clock, FeedAccount account,
    NiftyContracts contracts, FeedHours hours, Func<OptionContract?> held)
{
    internal async IAsyncEnumerable<SpotTick> RunAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var attempts = 0;
        DateTimeOffset? last = null, lastExchange = null;
        while (clock.GetUtcNow() < hours.Close)
        {
            ct.ThrowIfCancellationRequested();
            await account.CheckAsync(ct);
            var ticks = Channel.CreateBounded<SpotTick>(new BoundedChannelOptions(64)
            {
                SingleReader = true, SingleWriter = true
            });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pump = ReceiveAsync(ticks.Writer, stop.Token);
            int code;
            try
            {
                await foreach (var tick in ticks.Reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    await account.CheckAsync(ct);
                    var now = clock.GetUtcNow();
                    if (now >= hours.Close) yield break;
                    if (!QuoteBook.Fresh(tick.ReceivedAt, now) ||
                        tick.ExchangeAt is { } exchange && (!QuoteBook.Fresh(exchange, now) || exchange < lastExchange) ||
                        tick.ReceivedAt < last)
                        throw new PortfolioError(409, "Stale or out-of-order NIFTY spot observation.");
                    // The session records gaps and locks entries. Do not discard the first fresh exit quote.
                    last = tick.ReceivedAt;
                    lastExchange = tick.ExchangeAt;
                    attempts = 0;
                    yield return tick;
                }
            }
            finally
            {
                await stop.CancelAsync();
                code = await pump;
            }
            ct.ThrowIfCancellationRequested();
            if (code == 4401) throw await account.RejectAsync(ct);
            if (code == 4403) throw new PortfolioError(403, "quote-permission-denied");
            if (code == 4429) throw new PortfolioError(429, "Market data connection limit reached.");
            if (clock.GetUtcNow() >= hours.Close) yield break;
            if (++attempts > 3)
                throw new PortfolioError(503, "NIFTY spot stream lost; verify continuity before resuming.");
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempts), ct);
        }
    }

    // Timestamp at the socket, not when the worker finishes a database write or model review.
    // Every connection starts from an empty book and new subscriptions; never drop a spot tick.
    private async Task<int> ReceiveAsync(ChannelWriter<SpotTick> writer, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Arm()
        {
            var remaining = (account.Expires < hours.Close ? account.Expires : hours.Close) - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) deadline.Cancel();
            else deadline.CancelAfter(remaining < QuoteBook.MaxAge ? remaining : QuoteBook.MaxAge);
        }
        try
        {
            Arm();
            var token = deadline.Token;
            using var socket = await account.ConnectAsync(sockets, token);
            await account.CheckAsync(token);
            var provider = account.Provider;
            var book = new QuoteBook(provider, contracts);
            await provider.SubscribeAsync(socket, book.Subscribe(null, held()), token);
            var buffer = new byte[256 * 1024];
            while (true)
            {
                var length = 0;
                WebSocketReceiveResult result;
                do
                {
                    if (length == buffer.Length) throw new InvalidDataException();
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), token);
                    if (result.MessageType == WebSocketMessageType.Close) return (int?)result.CloseStatus ?? 1006;
                    length += result.Count;
                } while (!result.EndOfMessage);

                var received = clock.GetUtcNow();
                if (received >= hours.Close) return 1000;
                if (received >= account.Expires) return 4401;
                if (received < hours.Open) throw new PortfolioError(409, "Invalid session clock.");
                foreach (var packet in provider.Decode(new(buffer, 0, length), result.MessageType))
                {
                    var position = held();
                    var tick = book.Apply(packet, received, position);
                    if (tick is not null)
                    {
                        Arm();
                        if (!writer.TryWrite(tick)) throw new PortfolioError(503, "NIFTY spot processing fell behind.");
                    }
                    if (packet.Id != provider.IndexId || packet.Price <= 0) continue;
                    var ids = book.Subscribe(packet.Price, position);
                    if (ids.Length != 0) await provider.SubscribeAsync(socket, ids, token);
                }
            }
        }
        catch (KiteCandleException e) when (e.Code == KiteCandleException.ReloginRequired) { return 4401; }
        catch (OperationCanceledException) { return clock.GetUtcNow() >= account.Expires ? 4401 : 408; }
        catch (Exception e) when (e is WebSocketException or HttpRequestException) { return 1006; }
        catch (Exception e) when (ScalpFeed.InvalidData(e))
        {
            throw new PortfolioError(503, "NIFTY stream data could not be verified.");
        }
        finally { writer.TryComplete(); }
    }
}
