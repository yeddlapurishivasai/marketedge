using System.Globalization;
using System.Net;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    // The only owner-chat entry into the fill engine: the caller supplies neither observations nor a clock.
    public async Task<object> RunManualPaperAsync(PortfolioActor actor, Guid id, BrokerCandles candles,
        IManualYahooCandle yahoo, SwingPortfolioContextService source,
        CancellationToken ct)
    {
        var book = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == actor.TenantId, ct) ?? throw Missing();
        await AuthorizeAsync(book, actor, "manualPaperRun", ct);
        var now = clock.GetUtcNow();
        var session = await PaperEvaluationSessionAsync(book, now, ct);
        if (session is null)
            return new { status = "market_closed", portfolioId = id, market = book.Market, tradingWrites = 0 };
        var window = PaperEvaluationWindow(session, now);
        var slot = "intraday";
        if (actor.ScheduleJobId is { } jobId)
        {
            var job = await db.Set<SwingScheduleJob>().AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId
                && j.PortfolioId == id && j.PrincipalId == actor.PrincipalId, ct);
            if (job is null || job.Session != session.Date || job.Slot is not ("morning" or "afternoon") || job.DueAt != window)
                throw Conflict("Scheduled evaluation does not match the current candle.");
            slot = job.Slot;
        }
        if (window <= session.Open)
            return new { status = "waiting_for_first_candle", portfolioId = id, market = book.Market, tradingWrites = 0 };
        var tick = await db.Set<PortfolioTick>().AsNoTracking().SingleOrDefaultAsync(t =>
            t.PortfolioId == id && t.Session == session.Date && t.WindowStart == window, ct);
        if (tick is not null) return Replay(tick);

        var held = await SwingPositions(book).AsNoTracking().Where(p => p.Status == "open")
            .OrderBy(p => p.Ticker).Select(p => p.Ticker).ToListAsync(ct);
        var (regime, verified) = await ResolveRegimeAsync(book, session, now, ct);
        var eligible = verified && regime is ("risk_on" or "selective_risk_on" or "caution" or "mixed");
        var plans = SessionPlans(book, session, now);
        var candidates = eligible
            ? await (from item in ActiveItems(book, session.Date, now).AsNoTracking()
                     where item.ReviewState != "suspend" && item.ReviewState != "review_unavailable"
                         && plans.Any()
                     orderby item.Rank, item.Ticker select item.Ticker).ToListAsync(ct)
            : [];
        var allowYahoo = config?.GetValue<bool>("Portfolios:AllowYahooFills") == true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var observations = new List<PortfolioObservedPrice>();
        try
        {
            foreach (var ticker in held.Concat(candidates).Distinct(StringComparer.Ordinal).Take(150))
            {
                if (!ValidTicker(ticker)) throw Conflict("Invalid symbol in saved paper state.");
                PortfolioObservedPrice? mark = null;
                if (book.Market == "india")
                {
                    try { mark = await ReadBrokerCandleAsync(actor, id, ticker, window, candles, limit.Token, ownerCommand: true); }
                    catch (PortfolioError e) when (allowYahoo && e.Message is
                        ("relogin-required" or "quote-permission-denied" or "broker-not-configured" or
                         "provider-unavailable" or "broker-session-changed" or "broker-credential-unavailable")) { }
                }
                if (mark is null && allowYahoo && await yahoo.ReadAsync(book.Market, ticker, window, limit.Token) is { } price)
                    mark = new(ticker, price, window, "yahoo");
                if (mark is not null) observations.Add(mark);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PortfolioError(503, "Paper candle collection timed out. No evaluation submitted."); }
        if ((held.Count > 0 || candidates.Count > 0) && observations.Count == 0)
            throw Conflict("No permitted fresh completed candles. No paper evaluation submitted.");
        var finished = clock.GetUtcNow();
        var deadline = window == session.Close ? session.Close.Add(FinalCandleGrace) : session.Close;
        if (finished < now || finished >= deadline || PaperEvaluationWindow(session, finished) != window)
            throw Conflict("Evaluation window elapsed. No paper evaluation submitted.");
        return await ExecuteTickCoreAsync(actor, id, new(Guid.NewGuid(), book.Revision, slot, observations, null, window),
            allowYahoo, source, ct, ownerCommand: true);
    }
}

public interface IManualYahooCandle
{
    Task<decimal?> ReadAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct);
}

public sealed class ManualYahooCandle(HttpClient http, CandleReads? reads = null) : IManualYahooCandle
{
    public Task<decimal?> ReadAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct) =>
        reads == null ? FetchAsync(market, ticker, end, ct)
            : reads.ReadAsync("yahoo", Guid.Empty, Guid.Empty, market, ticker, end, token => FetchAsync(market, ticker, end, token), ct);

    private async Task<decimal?> FetchAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct)
    {
        var benchmark = (market, ticker) is ("india", "^NSEI") or ("us", "^GSPC");
        if (market is not ("india" or "us") || ticker.Length is 0 or > 30 || !benchmark && !ticker.All(c =>
            char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || ".-&".Contains(c))) throw new PortfolioError(400, "Invalid symbol.");
        var symbol = benchmark ? ticker : market == "india" ? ticker + ".NS" : ticker.Replace('.', '-');
        var start = end.AddMinutes(-5).ToUnixTimeSeconds();
        var url = FormattableString.Invariant($"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?period1={start}&period2={end.ToUnixTimeSeconds()}&interval=5m&includePrePost=false");
        try
        {
            using var r = await http.GetAsync(url, ct);
            if (r.StatusCode == HttpStatusCode.NotFound) return null;
            if (!r.IsSuccessStatusCode) throw new PortfolioError(503, "Yahoo five-minute candle unavailable.");
            using var doc = JsonDocument.Parse(await r.Content.ReadAsByteArrayAsync(ct));
            return ReadChart(doc.RootElement, symbol, start);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new PortfolioError(503, "Yahoo five-minute candle could not be verified."); }
    }

    internal static decimal? ReadChart(JsonElement root, string symbol, long start)
    {
        var chart = root.GetProperty("chart");
        var results = chart.GetProperty("result");
        if (chart.GetProperty("error").ValueKind != JsonValueKind.Null || results.GetArrayLength() != 1)
            throw new PortfolioError(503, "Invalid candle result.");
        var row = results[0];
        var meta = row.GetProperty("meta");
        if (meta.GetProperty("symbol").GetString() != symbol || meta.GetProperty("dataGranularity").GetString() != "5m")
            throw new PortfolioError(503, "Wrong candle symbol or interval.");
        if (!row.TryGetProperty("timestamp", out var stamps) || stamps.ValueKind == JsonValueKind.Null) return null;
        var quote = row.GetProperty("indicators").GetProperty("quote")[0];
        decimal? result = null;
        for (var i = 0; i < stamps.GetArrayLength(); i++)
        {
            if (stamps[i].GetInt64() != start) continue;
            if (result.HasValue) throw new PortfolioError(503, "Duplicate candle.");
            var prices = new decimal[4];
            var fields = new[] { "open", "high", "low", "close" };
            for (var k = 0; k < fields.Length; k++)
            {
                var values = quote.GetProperty(fields[k]);
                if (values.GetArrayLength() != stamps.GetArrayLength()) throw new PortfolioError(503, "Incomplete candle data.");
                var value = values[i];
                if (value.ValueKind == JsonValueKind.Null) return null;
                if (!value.TryGetDecimal(out prices[k]) || prices[k] is <= 0 or > 1_000_000_000)
                    throw new PortfolioError(503, "Invalid candle price.");
            }
            if (prices[2] > Math.Min(prices[0], prices[3]) || prices[1] < Math.Max(prices[0], prices[3]))
                throw new PortfolioError(503, "Invalid candle range.");
            result = decimal.Round(prices[3], 6);
        }
        return result;
    }
}
