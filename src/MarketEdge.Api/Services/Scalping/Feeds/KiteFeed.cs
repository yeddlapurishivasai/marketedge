using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services.Scalping;

internal sealed class KiteFeed : INiftyProvider
{
    public long IndexId => 256265;
    public bool DiscardInitialSnapshot => false;
    public string MasterUrl => $"{Origin}/instruments";

    public void Authorize(HttpRequestMessage request, string key, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("token", $"{key}:{token}");
        request.Headers.Add("X-Kite-Version", "3");
    }

    public string HistoryUrl(long instrumentId, DateTimeOffset open, DateTimeOffset end) => FormattableString.Invariant(
        $"{Origin}/instruments/historical/{instrumentId}/minute?from={QueryTime(open.ToOffset(Ist))}&to={QueryTime(end.ToOffset(Ist).AddSeconds(-1))}");

    public MinuteBar[] ParseHistory(JsonElement root, long instrumentId)
    {
        if (!Property(root, "status").ValueEquals("success")) throw new InvalidDataException();
        var candles = Property(Property(root, "data"), "candles");
        return candles.EnumerateArray().Select(row =>
        {
            if (row.GetArrayLength() != 6 || row[0].GetString() is not { } timestamp ||
                !TryBarStart(timestamp, out var time) || row[5].GetInt64() < 0)
                throw new InvalidDataException();
            return new MinuteBar(time.ToUniversalTime(), Price(row[1]), Price(row[2]), Price(row[3]), Price(row[4]))
                { Volume = instrumentId == IndexId ? 0 : row[5].GetInt64() };
        }).ToArray();
    }

    public Task<WebSocket> ConnectAsync(IFeedSocketFactory sockets, string key, string token, CancellationToken ct) =>
        sockets.ConnectAsync(new Uri($"wss://ws.kite.trade/?api_key={Uri.EscapeDataString(key)}&access_token={Uri.EscapeDataString(token)}"), null, ct);

    public async Task SubscribeAsync(WebSocket socket, long[] ids, CancellationToken ct)
    {
        var subscribe = JsonSerializer.SerializeToUtf8Bytes(new { a = "subscribe", v = ids });
        var mode = JsonSerializer.SerializeToUtf8Bytes(new { a = "mode", v = new object[] { "full", ids } });
        await socket.SendAsync(subscribe, WebSocketMessageType.Text, true, ct);
        await socket.SendAsync(mode, WebSocketMessageType.Text, true, ct);
    }

    // https://kite.trade/docs/connect/v3/websocket/ — prices in paise, timestamps in seconds.
    public FeedPacket[] Decode(ArraySegment<byte> message, WebSocketMessageType type)
    {
        if (type == WebSocketMessageType.Text)
        {
            using var text = JsonDocument.Parse(message.AsMemory());
            if (Property(text.RootElement, "type").ValueEquals("error"))
                throw new PortfolioError(503, "Kite market data subscription failed.");
            return [];
        }
        if (message.Count == 1) return []; // heartbeat
        var bytes = message.AsSpan();
        var count = BinaryPrimitives.ReadUInt16BigEndian(bytes);
        bytes = bytes[2..];
        var packets = new List<FeedPacket>();
        static int Field(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
        for (var i = 0; i < count; ++i)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            var row = bytes.Slice(2, length);
            bytes = bytes[(length + 2)..];
            if (length is 8 or 28 or 44) continue; // Before full mode, no timestamp or depth.
            var id = BinaryPrimitives.ReadUInt32BigEndian(row);
            var price = Field(row, 4) / 100m;
            if (length == 32 && id == IndexId)
                packets.Add(new(id, price, DateTimeOffset.FromUnixTimeSeconds(Field(row, 28))));
            else if (length == 184 && id != IndexId)
                packets.Add(new(id, price, DateTimeOffset.FromUnixTimeSeconds(Field(row, 60)), "",
                    Field(row, 68) / 100m, Field(row, 64), Field(row, 128) / 100m, Field(row, 124)));
            else throw new InvalidDataException();
        }
        if (!bytes.IsEmpty) throw new InvalidDataException();
        return packets.ToArray();
    }
}
