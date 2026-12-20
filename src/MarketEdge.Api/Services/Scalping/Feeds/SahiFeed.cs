using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using Google.Protobuf;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services.Scalping;

internal sealed class SahiFeed : INiftyProvider
{
    public long IndexId => 10854;
    public bool DiscardInitialSnapshot => true;
    public string MasterUrl => "https://assets.sahi.com/external/instruments.csv";

    public void Authorize(HttpRequestMessage request, string key, string token) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public string HistoryUrl(long instrumentId, DateTimeOffset open, DateTimeOffset end) => FormattableString.Invariant(
        $"https://direct.sahi.com/v1/marketdata/candles?instrument_id={instrumentId}&size=1m&from={open.ToUnixTimeMilliseconds()}&to={end.ToUnixTimeMilliseconds() - 1}&include_partial=false");

    public MinuteBar[] ParseHistory(JsonElement root, long instrumentId)
    {
        if (Property(root, "instrument_id").GetInt64() != instrumentId || !Property(root, "size").ValueEquals("1m") ||
            Property(root, "has_more").ValueKind != JsonValueKind.False) throw new InvalidDataException();
        return Property(root, "candles").EnumerateArray().Select(row =>
        {
            if (row.GetArrayLength() != 6 || row[5].GetInt64() < 0) throw new InvalidDataException();
            return new MinuteBar(DateTimeOffset.FromUnixTimeMilliseconds(row[0].GetInt64()),
                row[1].GetInt64() / 100m, row[2].GetInt64() / 100m, row[3].GetInt64() / 100m, row[4].GetInt64() / 100m)
                { Volume = instrumentId == IndexId ? 0 : row[5].GetInt64() };
        }).ToArray();
    }

    public Task<WebSocket> ConnectAsync(IFeedSocketFactory sockets, string key, string token, CancellationToken ct) =>
        sockets.ConnectAsync(new Uri("wss://direct.sahi.com/v1/stream/marketdata"), token, ct);

    // sahi.direct.marketdata.v1: https://docs.sahi.com/api/v1/reference/market-data/#schema
    public async Task SubscribeAsync(WebSocket socket, long[] ids, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        using var output = new CodedOutputStream(bytes, leaveOpen: true);
        var packedLength = ids.Sum(CodedOutputStream.ComputeInt64Size);
        output.WriteRawTag(10); // ClientMessage.subscribe
        output.WriteLength(3 + CodedOutputStream.ComputeLengthSize(packedLength) + packedLength);
        output.WriteRawTag(8);
        output.WriteEnum(3); // DEPTH
        output.WriteRawTag(18);
        output.WriteLength(packedLength);
        foreach (var id in ids) output.WriteInt64(id);
        output.Flush();
        await socket.SendAsync(bytes.ToArray(), WebSocketMessageType.Binary, true, ct);
    }

    public FeedPacket[] Decode(ArraySegment<byte> message, WebSocketMessageType type)
    {
        if (type != WebSocketMessageType.Binary) throw new InvalidDataException();
        using var input = new CodedInputStream(message.Array!, message.Offset, message.Count);
        var variant = input.ReadTag();
        using var body = input.ReadBytes().CreateCodedInput();
        if (!input.IsAtEnd) throw new InvalidDataException();
        if (variant == 10) return []; // Ack
        if (variant == 42) throw new PortfolioError(503, "Sahi market data subscription failed.");
        if (variant is not (18 or 26 or 34)) throw new InvalidDataException();

        long id = 0, price = 0;
        int segment = 0, instrument = 0;
        DateTimeOffset? time = null;
        (decimal Price, int Quantity)? bid = null, ask = null;
        while (!body.IsAtEnd)
        {
            switch (body.ReadTag())
            {
                case 8: id = body.ReadInt64(); break;
                case 16: segment = body.ReadEnum(); break;
                case 24: instrument = body.ReadEnum(); break;
                case 32: price = body.ReadInt64(); break;
                case 40: time = DateTimeOffset.FromUnixTimeMilliseconds(body.ReadInt64()); break;
                case 90 when bid is null: bid = Level(body); break;
                case 98 when ask is null: ask = Level(body); break;
                default: body.SkipLastField(); break;
            }
        }
        if (segment == 1 && instrument == 1 && id == IndexId) return [new(id, price / 100m, time)];
        if (segment != 3 || instrument is not (5 or 6) || variant != 34 || id == IndexId)
            throw new InvalidDataException();
        return [new(id, price / 100m, time, instrument == 5 ? "CE" : "PE",
            bid?.Price ?? 0, bid?.Quantity ?? 0, ask?.Price ?? 0, ask?.Quantity ?? 0)];
    }

    private static (decimal Price, int Quantity) Level(CodedInputStream body)
    {
        using var level = body.ReadBytes().CreateCodedInput();
        long price = 0;
        int qty = 0;
        while (!level.IsAtEnd)
        {
            switch (level.ReadTag())
            {
                case 8: price = level.ReadInt64(); break;
                case 16: qty = checked((int)level.ReadInt64()); break;
                default: level.SkipLastField(); break;
            }
        }
        return (price / 100m, qty);
    }
}
