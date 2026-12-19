using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services;

public sealed class SahiCandleClient(IHttpClientFactory clients, TimeProvider clock)
{
    private readonly SemaphoreSlim _refresh = new(1);
    private Dictionary<string, long>? _instruments;
    private DateTime _day;

    private async Task<long?> ResolveAsync(HttpClient http, string symbol, CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            var day = clock.GetUtcNow().ToOffset(Ist).AddHours(-6).Date;
            if (_instruments is null || day != _day)
            {
                var bytes = await http.GetByteArrayAsync("https://assets.sahi.com/external/instruments.csv", ct);
                using var stream = new MemoryStream(bytes);
                _instruments = ReadMaster(stream, ct);
                _day = day;
            }
            if (!_instruments.TryGetValue(symbol, out var id)) return null;
            return id > 0 ? id : throw Unavailable();
        }
        finally { _refresh.Release(); }
    }

    internal static Dictionary<string, long> ReadMaster(Stream stream, CancellationToken ct)
    {
        using var csv = new TextFieldParser(stream);
        csv.SetDelimiters(",");
        var fields = csv.ReadFields() ?? throw Unavailable();
        int Column(string name)
        {
            var i = Array.IndexOf(fields, name);
            return i >= 0 && Array.LastIndexOf(fields, name) == i ? i : throw Unavailable();
        }
        int segment = Column("segment"), type = Column("instrument_type"), series = Column("series"),
            symbol = Column("symbol"), id = Column("id"), exchange = Column("exchange");
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        while (!csv.EndOfData)
        {
            ct.ThrowIfCancellationRequested();
            var row = csv.ReadFields();
            if (row?.Length != fields.Length) throw Unavailable();
            if (row[segment] != "NSE" || row[exchange] != "NSE" || row[type] != "STK" || row[series] != "EQ") continue;
            if (!long.TryParse(row[id], out var value) || value <= 0 || row[symbol].Length == 0) throw Unavailable();
            if (!ids.TryAdd(row[symbol], value)) ids[row[symbol]] = 0;
        }
        return ids.Count > 0 ? ids : throw Unavailable();
    }

    internal async Task<decimal?> ReadCloseAsync(string token, string symbol, DateTimeOffset end, CancellationToken ct)
    {
        if (end > clock.GetUtcNow() || end.UtcTicks % TimeSpan.FromMinutes(5).Ticks != 0) return null;
        using var http = clients.CreateClient(nameof(SahiCandleClient));
        try
        {
            if (await ResolveAsync(http, symbol, ct) is not { } id) return null;
            var from = end.AddMinutes(-5).ToUnixTimeMilliseconds();
            var to = end.ToUnixTimeMilliseconds() - 1;
            using var request = new HttpRequestMessage(HttpMethod.Get, FormattableString.Invariant(
                $"https://direct.sahi.com/v1/marketdata/candles?instrument_id={id}&size=5m&from={from}&to={to}&include_partial=false"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new KiteCandleException(KiteCandleException.ReloginRequired);
            if (response.StatusCode == HttpStatusCode.Forbidden) throw new KiteCandleException(KiteCandleException.QuotePermissionDenied);
            if (!response.IsSuccessStatusCode) throw Unavailable();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[32769];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token);
            if (count == bytes.Length) throw Unavailable();
            using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
            return ReadBar(json.RootElement, id, from);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            or FormatException or MalformedLineException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw Unavailable();
        }
    }

    internal static decimal? ReadBar(JsonElement data, long id, long start)
    {
        if (Property(data, "instrument_id").GetInt64() != id || Property(data, "size").GetString() != "5m" ||
            Property(data, "has_more").ValueKind != JsonValueKind.False) throw Unavailable();
        var rows = Property(data, "candles");
        if (rows.GetArrayLength() == 0) return null;
        var row = rows[0];
        if (rows.GetArrayLength() != 1 || row.GetArrayLength() != 6 || row[0].GetInt64() != start) throw Unavailable();
        long open = row[1].GetInt64(), high = row[2].GetInt64(), low = row[3].GetInt64(),
            close = row[4].GetInt64(), volume = row[5].GetInt64();
        if (low <= 0 || high > 100_000_000_000 || low > open || low > close || high < open || high < close || volume < 0)
            throw Unavailable();
        return volume == 0 ? null : close / 100m;
    }
}
