using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualBasic.FileIO;
using static MarketEdge.Api.Services.IndexLevelCalculator;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services;

public sealed class OptionChainService(MarketEdgeDbContext db, OptionsSettings settings, OptionsTokenCipher cipher,
    HttpClient http, TimeProvider clock)
{
    private static readonly SemaphoreSlim QuoteGate = new(1, 1);
    private static readonly SemaphoreSlim HistoryGate = new(1, 1);
    private static long nextQuote;
    private static long nextHistory;
    private const int MaxJsonBytes = 2 * 1024 * 1024;
    private const string VixKey = "NSE:INDIA VIX";
    private sealed record Listing(string Key, uint Token, DateOnly Expiry, string Kind, decimal Strike,
        int LotSize, decimal TickSize, bool Monthly);

    public async Task<OptionChainResult> RefreshAsync(string user, string indexCode, CancellationToken ct)
    {
        var inputs = await CaptureAsync(user, indexCode, null, ct);
        if (inputs is null) return new(indexCode, "disconnected");
        var pricing = await IndexPricingInputs.ResolveAsync(db, settings, indexCode, inputs.Cutoff, ct);
        return new(indexCode, "completed", inputs.Levels, Prepare(inputs, pricing).Market);
    }

    internal static (AnalysisMarket Market, PricedExpiry[] Prices) Prepare(AnalysisInputs input, OptionsSettings pricing)
    {
        var prices = input.Slots.Where(s => s.Expiry.HasValue).DistinctBy(s => s.Expiry)
            .Select(s => OptionPricing.Price(input, s, pricing)).ToArray();
        var warnings = input.Levels.Warnings.ToList();
        if (!string.IsNullOrWhiteSpace(pricing.PricingSource)) warnings.Add(pricing.PricingSource);
        return (new(input.Levels, input.Cutoff, input.DayTarget, input.DayLabel, input.Slots,
            prices.Select(p => p.Metrics).ToArray(), IndexRangeEngine.Statistics(input), warnings), prices);
    }

    internal async Task<AnalysisInputs?> CaptureAsync(string user, string indexCode, string? slot, CancellationToken ct)
    {
        OptionsWorkspaceService.ValidateIndex(indexCode);
        if (slot != null && !AnalysisCalendar.IsSlot(slot)) throw new ArgumentException("Unsupported analysis slot.", nameof(slot));
        var now = clock.GetUtcNow();
        var connection = await db.OptionsConnections.AsNoTracking().SingleOrDefaultAsync(x => x.UserKey == user, ct);
        if (!settings.Configured || connection?.Status != "connected" || connection.LoginAt is null
            || connection.LoginAt > now.UtcDateTime || connection.ExpiresAt is null || connection.ExpiresAt <= now.UtcDateTime
            || string.IsNullOrWhiteSpace(connection.BrokerUserId) || string.IsNullOrWhiteSpace(connection.EncryptedToken))
            return null;

        var access = cipher.Decrypt(user, connection.EncryptedToken);
        if (!CredentialPart(settings.KiteApiKey) || !CredentialPart(access))
            throw new InvalidOperationException("Invalid Zerodha configuration. Reconnect and retry.");
        var auth = new AuthenticationHeaderValue("token", $"{settings.KiteApiKey}:{access}");
        var current = db.OptionsConnections.AsNoTracking().Where(x => x.UserKey == user && x.Id == connection.Id
            && x.BrokerUserId == connection.BrokerUserId && x.LoginAt == connection.LoginAt
            && x.Status == "connected" && x.UpdatedAt == connection.UpdatedAt && x.EncryptedToken == connection.EncryptedToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var start = now.ToOffset(Ist);
            var inputs = await ReadLevels(indexCode, slot, connection.LoginAt.Value, auth, start, deadline.Token);
            var expires = await current.Select(x => x.ExpiresAt).SingleOrDefaultAsync(deadline.Token);
            var finished = clock.GetUtcNow().ToOffset(Ist);
            if (expires is null || expires <= finished.UtcDateTime) return null;
            AnalysisCalendar.CheckBoundary(start, finished, inputs.Sessions.GetValueOrDefault(DateOnly.FromDateTime(start.Date)));
            if (inputs.Levels.Basis == "live" && finished - inputs.Levels.SpotObservedAt > TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("The spot quote expired during refresh. Please retry.");
            return inputs with { ConnectionId = connection.Id, BrokerId = connection.BrokerUserId,
                ConnectionUpdatedAt = connection.UpdatedAt };
        }
        catch (KiteCandleException ex) when (ex.Code == KiteCandleException.ReloginRequired)
        {
            // Only invalidate the rejected login, never a replacement login made while refreshing.
            await current.ExecuteUpdateAsync(set => set.SetProperty(b => b.Status, "relogin-required")
                .SetProperty(b => b.EncryptedToken, (string?)null)
                .SetProperty(b => b.LastError, "Zerodha rejected the session. Re-login required.")
                .SetProperty(b => b.UpdatedAt, clock.GetUtcNow().UtcDateTime), ct);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Zerodha took too long to return levels. Please refresh again.");
        }
        catch (Exception ex) when (IsDataFailure(ex, ct))
        {
            throw new InvalidOperationException("Zerodha index quote unavailable. Check market-data access and retry.");
        }
    }

    private static bool IsDataFailure(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && !ct.IsCancellationRequested
        || ex is HttpRequestException or IOException or MalformedLineException
        or KiteCandleException { Code: not KiteCandleException.ReloginRequired };

    private async Task<AnalysisInputs> ReadLevels(string code, string? slot, DateTime loginAt, AuthenticationHeaderValue auth,
        DateTimeOffset start, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(start.Date);
        var index = await db.OptionsIndices.AsNoTracking().SingleOrDefaultAsync(x => x.Code == code, ct);
        var exchange = code == "NIFTY50" ? "NFO" : "BFO";
        if (index is null || index.DerivativeExchange != exchange ||
            index.SpotSymbol != (code == "NIFTY50" ? "NSE:NIFTY 50" : "BSE:SENSEX"))
            throw new InvalidOperationException("Index reference data unavailable. Check the options database setup.");
        var sessions = await db.OptionsSessions.AsNoTracking().Where(x => x.IndexCode == code
                && (x.Exchange == "" || x.Exchange == (code == "NIFTY50" ? "NSE" : "BSE"))
                && x.SessionDate >= today.AddDays(-550) && x.SessionDate <= today.AddMonths(4))
            .ToDictionaryAsync(x => x.SessionDate, ct);
        var session = sessions.GetValueOrDefault(today);
        var warnings = new List<string>();
        List<Listing> listings = [];
        Listing? crude = null;
        try
        {
            var futures = await Instruments("MCX", "CRUDEOIL", auth, ct);
            var front = futures.Where(x => x.Expiry > today).GroupBy(x => x.Expiry).MinBy(g => g.Key);
            if (front?.Count() == 1) crude = front.Single();
            else warnings.Add("No unambiguous front-month MCX CRUDEOIL future was listed.");
        }
        catch (Exception ex) when (IsDataFailure(ex, ct))
        {
            warnings.Add("Zerodha MCX listings unavailable. Crude oil is omitted.");
        }
        try
        {
            var name = code == "NIFTY50" ? "NIFTY" : "SENSEX";
            listings = await Instruments(exchange, name, auth, ct);
        }
        catch (Exception ex) when (IsDataFailure(ex, ct))
        {
            warnings.Add("Zerodha option listings could not be fetched. Chart levels are independent.");
        }
        var active = listings.Where(x => AnalysisCalendar.Active(x.Expiry, start, sessions.GetValueOrDefault(x.Expiry))).ToArray();
        var listed = active.Where(x => x.Kind != "FUT")
            .Select(x => new Contract(x.Key, x.Token, x.Expiry, x.Strike, x.Kind == "CE", x.Monthly)).ToList();
        var contracts = SelectExpiries(listed, today, warnings, out var dates);
        var calendar = AnalysisCalendar.Resolve(start, sessions, dates);
        var target = calendar.Slots.FirstOrDefault(x => x.Id == slot)?.Expiry;
        if (calendar.DayTarget == null) warnings.Add("No verified upcoming session close. Check the exchange calendar.");
        if (contracts.Length == 0) warnings.Add("No eligible Zerodha expiries available.");
        var chain = active.Where(x => dates.Contains(x.Expiry) && x.Kind != "FUT").ToArray();
        var futuresForChain = active.Where(x => x.Kind == "FUT" && dates.Any(d => d <= x.Expiry)
                && AnalysisCalendar.HasHours(sessions.GetValueOrDefault(x.Expiry)))
            .OrderBy(x => x.Expiry).Take(3).ToArray();
        if (chain.Any(c => c.LotSize <= 0 || c.TickSize <= 0))
            warnings.Add("Some listed options lack valid lot or tick sizes. Their OI is independent of pricing.");
        var quotes = new Dictionary<string, Interest>();
        var preliminary = new List<DerivativeBook>();
        foreach (var batch in chain.Concat(futuresForChain).Chunk(150))
        {
            try
            {
                var data = await Quotes(batch.Select(x => x.Key), auth, ct);
                preliminary.AddRange(ReadBooks(data, batch, quotes, clock.GetUtcNow()));
            }
            catch (Exception ex) when (IsDataFailure(ex, ct))
            {
                if (!warnings.Contains("Incomplete Zerodha option quotes."))
                    warnings.Add("Incomplete Zerodha option quotes.");
                if (ex is KiteCandleException { Code: KiteCandleException.QuotePermissionDenied }) break;
            }
        }

        var context = await MarketQuotes(index.SpotSymbol, crude?.Key, warnings, auth, ct);
        var (spotToken, spot, quoteAt) = ReadSpot(context, index.SpotSymbol);
        var historyAt = clock.GetUtcNow().ToOffset(Ist);
        AnalysisCalendar.CheckBoundary(start, historyAt, session);
        var daily = await History(spotToken, auth, historyAt, sessions, 0, warnings, ct);
        var intraday = await History(spotToken, auth, historyAt, sessions, 5, warnings, ct);
        if (calendar.Slots.FirstOrDefault(s => s.Id == slot)?.Sessions > 12
            && calendar.DayTarget?.Date == historyAt.Date && session?.OpenTime <= TimeOnly.FromDateTime(historyAt.DateTime))
        {
            // Monthly paths need historical intraday starts far enough back to observe the entire path.
            var before = new DateTimeOffset(historyAt.Date.AddDays(-45), Ist);
            var earlier = await History(spotToken, auth, before, sessions, 5, warnings, ct, lookback: 99);
            intraday.InsertRange(0, earlier);
        }

        var lastClose = AnalysisCalendar.LastClose(historyAt, sessions);
        var inSession = AnalysisCalendar.HasHours(session) && session!.OpenTime <= TimeOnly.FromDateTime(historyAt.DateTime)
            && session.CloseTime > TimeOnly.FromDateTime(historyAt.DateTime);
        var closingBar = !inSession && lastClose is { } completed
            ? daily.LastOrDefault(b => b.At.Date == completed.Date) : null;
        var selected = Shortlist(preliminary, closingBar?.Close ?? spot, target);
        var requote = chain.Where(x => selected.Contains(x.Key)).Concat(futuresForChain).ToArray();
        JsonElement final = default;
        if (requote.Length > 0)
        {
            try
            {
                final = await Quotes(requote.Select(x => x.Key).Prepend(index.SpotSymbol), auth, ct);
                var latest = ReadSpot(final, index.SpotSymbol);
                if (latest.Token != spotToken) throw Unavailable();
                (_, spot, quoteAt) = latest;
            }
            catch (Exception ex) when (IsDataFailure(ex, ct))
            {
                warnings.Add("Final derivatives quote failed. Retrying spot only; no earlier book will be used.");
                final = default;
                var latest = ReadSpot(await Quotes([index.SpotSymbol], auth, ct), index.SpotSymbol);
                if (latest.Token != spotToken) throw Unavailable();
                (_, spot, quoteAt) = latest;
            }
        }

        var cutoff = clock.GetUtcNow().ToOffset(Ist);
        AnalysisCalendar.CheckBoundary(start, cutoff, session);
        var live = inSession;
        bool Fresh(DateTimeOffset at, int seconds) => at.Date == cutoff.Date && at <= cutoff
            && at >= cutoff.AddSeconds(-seconds) && !(session?.OpenTime > TimeOnly.FromDateTime(at.DateTime));
        bool Closing(DateTimeOffset at) => lastClose is { } close && at <= cutoff
            && at >= close.AddMinutes(-15) && at <= close.AddMinutes(15);
        bool LastSession(DateTimeOffset at) => lastClose is { } close && at <= cutoff
            && at.Date == close.Date && at >= close.AddMinutes(-15);
        var observed = quoteAt.GetValueOrDefault();
        var fromDailyClose = false;
        if (session is null || session.IsTradingDay && !AnalysisCalendar.HasHours(session))
        {
            if (!Fresh(observed, 30))
                throw new InvalidOperationException("Exchange hours are unavailable. Cannot verify the last trading session.");
            warnings.Add("Exchange hours unavailable. Today's daily candle and same-day expiry are excluded.");
            live = true;
        }
        if (live && !Fresh(observed, 30))
            throw new InvalidOperationException("Zerodha did not return a live spot quote from the last 30 seconds. Refresh again.");
        if (!live && !Closing(observed))
        {
            if (lastClose is not { } close)
                throw new InvalidOperationException("The exchange calendar does not identify the last completed trading session.");
            if (closingBar != null)
            {
                spot = closingBar.Close;
                observed = close;
                fromDailyClose = true;
                warnings.Add($"Using the Zerodha daily close for {close:yyyy-MM-dd} for planning only. Revalidate live.");
            }
            else if (LastSession(observed))
                warnings.Add("Using a dated Zerodha post-close update for planning only, not a closing print. Revalidate live.");
            else
                throw new InvalidOperationException($"Zerodha returned neither a closing reference nor a completed daily candle for {close:yyyy-MM-dd}. Check historical data access or retry during trading.");
        }
        var returned = final.ValueKind == JsonValueKind.Object
            ? ReadBooks(final, requote, quotes, cutoff).ToArray() : [];
        var books = returned.Where(b => live
                ? Fresh(b.ObservedAt, 30) && (b.ObservedAt - observed).Duration() <= TimeSpan.FromSeconds(5)
                : Closing(b.ObservedAt)).ToArray();
        if (books.Length < requote.Length) warnings.Add("Missing, invalid or out-of-sync derivative quotes were omitted.");
        var expiries = Options(contracts, quotes, spot, at => live ? Fresh(at, 60) : LastSession(at), warnings);
        if (!live && quotes.Values.Any(q => LastSession(q.ObservedAt) && !Closing(q.ObservedAt)))
            warnings.Add("Open interest includes dated post-close updates. Pricing still requires closing-window evidence.");
        var charts = new[] { Chart("5m", intraday, spot), Chart("1D", daily, spot),
            Chart("1W", Weeks(daily, today, sessions), spot) };
        var vix = ReadInput(context, VixKey, null, cutoff, warnings);
        var oil = crude is null ? null : ReadInput(context, crude.Key, crude, cutoff, warnings);
        var levels = new OptionLevelSummary(spot, observed, live ? "live" : "last-session", charts, expiries, warnings, vix, oil, fromDailyClose);
        var inputs = new AnalysisInputs(code, levels, cutoff, calendar.DayTarget, calendar.DayLabel, calendar.Slots,
            books, daily, intraday, [], [], null, sessions, loginAt);
        if (target is null) return inputs;

        var listedCount = chain.Count(b => b.Expiry == target);
        var requestedCount = requote.Count(b => b.Expiry == target && b.Kind != "FUT");
        var receivedCount = books.Count(b => b.Expiry == target && b.Kind != "FUT");
        inputs = inputs with { CoverageIssue = receivedCount < requestedCount || preliminary.Count(b => b.Expiry == target
            && b.Kind != "FUT") < listedCount ? "Incomplete or out-of-sync expiry quotes."
            : requestedCount < listedCount ? "Bounded strike sample; not all listings were re-quoted." : null };
        var stop = OptionPricing.CoveringFuture(inputs, target.Value);
        var contract = stop != null ? futuresForChain.Single(f => f.Key == stop.Symbol)
            : !live && OptionPricing.ClosingTime(inputs) != null
                ? futuresForChain.FirstOrDefault(f => f.Expiry >= target.Value && f.LotSize > 0
                    && f.TickSize is >= 0.000001m and <= 1_000_000m)
                : null;
        if (contract == null)
        {
            warnings.Add("No liquid same-index future covers this expiry.");
            var covered = returned.Where(b => b.Kind == "FUT" && b.Expiry >= target).ToArray();
            var issue = !futuresForChain.Any(f => f.Expiry >= target) ? "no-contract"
                : covered.Length == 0 ? "missing-quote"
                : !covered.Any(b => books.Contains(b)) ? "stale-quote"
                : "illiquid-future";
            return inputs with { FutureIssue = issue };
        }
        // A completed futures candle can support a dated exit illustration, never an option fill or a live quote.
        return inputs with
        {
            StopFuture = contract.Key,
            ClosingFuture = stop == null ? new(contract.Key, contract.Expiry, contract.TickSize) : null,
            Future5 = await History(contract.Token, auth, cutoff, sessions, 5, warnings, ct, contract.Key),
            Future15 = await History(contract.Token, auth, cutoff, sessions, 15, warnings, ct, contract.Key)
        };
    }

    private static (uint Token, decimal Spot, DateTimeOffset? At) ReadSpot(JsonElement data, string key)
    {
        var quote = Property(data, key);
        var instrument = Property(quote, "instrument_token");
        if (instrument.ValueKind != JsonValueKind.Number || !instrument.TryGetUInt32(out var token)
            || token == 0) throw Unavailable();
        return (token, Price(Property(quote, "last_price")), Observed(quote, out var observed) ? observed : null);
    }

    private static IEnumerable<DerivativeBook> ReadBooks(JsonElement data, Listing[] requested,
        Dictionary<string, Interest> quotes, DateTimeOffset now)
    {
        static long? Quantity(JsonElement obj, string key)
        {
            var value = Property(obj, key);
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n >= 0 ? n : null;
        }
        static decimal? OptionalPrice(JsonElement price) =>
            price.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
            price.ValueKind == JsonValueKind.Number && price.TryGetDecimal(out var n) && n == 0 ? null : Price(price);
        static (decimal?, long?) Top(JsonElement depth, string key)
        {
            if (depth.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return default;
            var rows = Property(depth, key);
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) return default;
            return (OptionalPrice(Property(rows[0], "price")), Quantity(rows[0], "quantity"));
        }

        foreach (var listing in requested)
        {
            DerivativeBook book;
            try
            {
                var q = Property(data, listing.Key);
                if (q.ValueKind != JsonValueKind.Object || Quantity(q, "instrument_token") != listing.Token ||
                    !Observed(q, out var at) || at > now) continue;
                var oi = Quantity(q, "oi");
                // OI does not depend on having a tradeable quote or valid contract sizing.
                if (oi.HasValue) quotes[listing.Key] = new(listing.Token, at, oi.Value);
                if (listing.TickSize <= 0 || listing.LotSize <= 0) continue;
                var depth = Property(q, "depth");
                var (bid, bidSize) = Top(depth, "buy");
                var (ask, askSize) = Top(depth, "sell");
                var last = OptionalPrice(Property(q, "last_price"));
                if (bid > ask || bid % listing.TickSize > 0 || ask % listing.TickSize > 0 || last % listing.TickSize > 0)
                    continue;
                DateTimeOffset? traded = Observed(q, out var time, "last_trade_time") && time <= at ? time : null;
                book = new(listing.Key, listing.Expiry, listing.Kind, listing.Strike, listing.LotSize, listing.TickSize,
                    bid, ask, bidSize, askSize, last, Quantity(q, "volume"), oi, at, traded);
            }
            catch (KiteCandleException) { continue; }
            yield return book;
        }
    }

    private static HashSet<string> Shortlist(List<DerivativeBook> books, decimal spot, DateOnly? target)
    {
        static decimal? Mid(DerivativeBook? b) => b?.Bid > 0 && b.Ask <= b.Bid * 1.2m ? (b.Bid + b.Ask) / 2 : null;
        // One final quote: up to 80 selected-expiry legs + 14 per other expiry (26 each on manual refresh).
        var selected = new HashSet<string>();
        foreach (var group in books.Where(b => b.Kind != "FUT").GroupBy(b => b.Expiry))
        {
            var budget = target is null ? 26 : group.Key == target ? 80 : 14;
            var options = group.OrderBy(b => Math.Abs(b.Strike - spot)).ThenBy(b => b.Strike).ToArray();
            var pairs = options.GroupBy(b => b.Strike).Where(g => g.Count() == 2).ToArray();
            var near = pairs.FirstOrDefault();
            // Locate likely ATM strikes only. Pricing recomputes forward from validated final quotes.
            var forward = Mid(books.FirstOrDefault(b => b.Kind == "FUT" && b.Expiry == group.Key))
                ?? near?.Key + Mid(near?.First(b => b.Kind == "CE")) - Mid(near?.First(b => b.Kind == "PE")) ?? spot;
            var paired = pairs.Take(1).Concat(pairs.OrderBy(g => Math.Abs(g.Key - forward)))
                .DistinctBy(g => g.Key).Take(3).ToArray();
            foreach (var b in paired.SelectMany(g => g)) selected.Add(b.Symbol);
            var atm = paired.MinBy(g => Math.Abs(g.Key - forward));
            var premium = atm?.Sum(b => Mid(b) ?? b.Last ?? 0) ?? 0;
            var move = Math.Max(premium, spot * 0.002m);
            var count = (budget - paired.Length * 2) / 2;
            foreach (var kind in new[] { "CE", "PE" })
            {
                var side = options.Where(b => b.Kind == kind && !selected.Contains(b.Symbol) &&
                    (kind == "CE" ? b.Strike > spot : b.Strike < spot)).ToArray();
                var liquid = side.Where(b => b.Bid > 0 && b.Ask <= b.Bid * 1.2m &&
                    b.BidSize >= b.LotSize && b.AskSize >= b.LotSize && b.Volume > 0 && b.OpenInterest > 0).ToArray();
                // Sample around skew, short and farther wing distances, not just the closest strikes.
                var distances = group.Key == target ? new[] { 0.85m, 1.4m, 2m, 2.8m, 3.5m } : new[] { 0.85m, 1.4m, 2m, 2.8m };
                var anchors = distances.SelectMany(distance =>
                    liquid.OrderBy(b => Math.Abs(Math.Abs(b.Strike - forward) - move * distance)).Take(Math.Max(1, count / distances.Length)));
                foreach (var b in anchors.Concat(liquid).Concat(side).DistinctBy(b => b.Symbol).Take(count))
                    selected.Add(b.Symbol);
            }
        }
        return selected;
    }

    private async Task<JsonElement> MarketQuotes(string spot, string? crude, List<string> warnings,
        AuthenticationHeaderValue auth, CancellationToken ct)
    {
        // A missing MCX entitlement must not prevent the NSE/BSE refresh.
        if (crude != null)
        {
            try { return await Quotes([spot, VixKey, crude], auth, ct); }
            catch (Exception ex) when (IsDataFailure(ex, ct))
            {
                warnings.Add("The combined Zerodha quote failed. Retrying without MCX.");
            }
        }
        try { return await Quotes([spot, VixKey], auth, ct); }
        catch (Exception ex) when (IsDataFailure(ex, ct))
        {
            warnings.Add("Zerodha could not return the combined index and VIX quote. Retrying spot only.");
            return await Quotes([spot], auth, ct);
        }
    }

    private static MarketInputQuote? ReadInput(JsonElement inputs, string key, Listing? future,
        DateTimeOffset now, List<string> warnings)
    {
        var label = future == null ? "India VIX" : "MCX CRUDEOIL";
        try
        {
            var quote = Property(inputs, key);
            var token = Property(quote, "instrument_token");
            if (token.ValueKind != JsonValueKind.Number || !token.TryGetUInt32(out var id) || id == 0
                || future != null && future.Token != id || !Observed(quote, out var at)
                || at > now || at < now.AddDays(-7)) throw Unavailable();
            var last = Price(Property(quote, "last_price"));
            var ohlc = Property(quote, "ohlc");
            decimal? Field(string field)
            {
                if (ohlc.ValueKind != JsonValueKind.Object) return null;
                var value = Property(ohlc, field);
                return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var price)
                    && price is >= 0.000001m and <= 1_000_000_000m ? price : null;
            }
            var previous = Field("close");
            var open = Field("open");
            var high = Field("high");
            var low = Field("low");
            if (low > high || open > high || open < low || last > high || last < low)
                open = high = low = null;
            if (previous is null || open is null || low is null || high is null)
                warnings.Add($"{label}: incomplete or inconsistent session prices. Missing values are not estimated.");
            return new(key, future?.Expiry, at, last, previous, open, high, low, now - at > TimeSpan.FromMinutes(5));
        }
        catch (KiteCandleException ex) when (ex.Code == KiteCandleException.ProviderUnavailable)
        {
            warnings.Add($"{label}: no usable dated Zerodha quote.");
            return null;
        }
    }

    private async Task<JsonElement> Quotes(IEnumerable<string> keys, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var query = string.Join("&", keys.Select(key => $"i={Uri.EscapeDataString(key)}"));
        await WaitForKite(QuoteGate, ct);
        return await GetDataAsync(http, $"{Origin}/quote?{query}", auth, ct, MaxJsonBytes);
    }

    private static async Task WaitForKite(SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var wait = (gate == QuoteGate ? nextQuote : nextHistory) - Environment.TickCount64;
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
            if (gate == QuoteGate) nextQuote = Environment.TickCount64 + 1100;
            else nextHistory = Environment.TickCount64 + 350;
        }
        finally { gate.Release(); }
    }

    private static bool Observed(JsonElement quote, out DateTimeOffset time, string field = "timestamp")
    {
        time = default;
        var raw = Property(quote, field);
        if (raw.ValueKind != JsonValueKind.String) return false;
        var text = raw.GetString()!;
        if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            time = new DateTimeOffset(local, Ist);
        else if (TryBarStart(text, out var timestamp)) time = timestamp.ToOffset(Ist);
        return time > DateTimeOffset.UnixEpoch;
    }

    private async Task<List<Listing>> Instruments(string exchange, string name, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Origin}/instruments/{exchange}");
        request.Headers.Authorization = auth;
        request.Headers.Add("X-Kite-Version", "3");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            await ReadDataAsync(response, 32 * 1024, ct);
            throw Unavailable();
        }
        using var csv = new TextFieldParser(await response.Content.ReadAsStreamAsync(ct));
        csv.SetDelimiters(",");
        var headers = csv.ReadFields() ?? throw Unavailable();
        int Column(string field)
        {
            var i = Array.IndexOf(headers, field);
            return i >= 0 ? i : throw Unavailable();
        }
        var market = Column("exchange");
        var underlying = Column("name");
        var kind = Column("instrument_type");
        var symbol = Column("tradingsymbol");
        var date = Column("expiry");
        var crude = exchange == "MCX";
        var price = crude ? -1 : Column("strike");
        var token = Column("instrument_token");
        var lotColumn = Array.IndexOf(headers, "lot_size");
        var tickColumn = Array.IndexOf(headers, "tick_size");
        var result = new List<Listing>();
        while (csv.ReadFields() is { } fields)
        {
            ct.ThrowIfCancellationRequested();
            if (fields.Length != headers.Length) continue;
            if (fields[market] != exchange || fields[underlying] != name
                || (crude ? fields[kind] != "FUT" : fields[kind] is not ("CE" or "PE" or "FUT"))) continue;
            decimal strike = 0;
            if (!DateOnly.TryParseExact(fields[date], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)
                || !crude && !decimal.TryParse(fields[price], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out strike)
                || !uint.TryParse(fields[token], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                continue;
            var future = fields[kind] == "FUT";
            if (future ? strike != 0 : strike is <= 0 or > 1_000_000_000m) continue;
            var suffix = future ? "FUT" : strike.ToString("0.######", CultureInfo.InvariantCulture) + fields[kind];
            var monthly = fields[symbol] == name + expiry.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + suffix;
            if (!monthly)
            {
                var month = "123456789OND"[expiry.Month - 1];
                if (future || fields[symbol] != FormattableString.Invariant($"{name}{expiry:yy}{month}{expiry:dd}{suffix}"))
                    continue;
            }
            var lot = 0;
            decimal tick = 0;
            if (lotColumn >= 0) int.TryParse(fields[lotColumn], NumberStyles.None, CultureInfo.InvariantCulture, out lot);
            if (tickColumn >= 0) decimal.TryParse(fields[tickColumn], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out tick);
            result.Add(new($"{exchange}:{fields[symbol]}", id, expiry, fields[kind], strike, lot, tick, monthly));
        }
        var duplicateTokens = result.GroupBy(x => x.Token).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var duplicateKeys = result.GroupBy(x => x.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return result.GroupBy(x => (x.Expiry, x.Kind, x.Strike)).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(x => !duplicateTokens.Contains(x.Token) && !duplicateKeys.Contains(x.Key)).ToList();
    }

    private async Task<List<Bar>> History(uint token, AuthenticationHeaderValue auth, DateTimeOffset now,
        Dictionary<DateOnly, OptionsExchangeSession> sessions, int minutes, List<string> warnings, CancellationToken ct,
        string? future = null, int lookback = 45)
    {
        var interval = minutes > 0 ? $"{minutes}minute" : "day";
        var label = future == null ? interval : $"{future} {interval}";
        var start = new DateTimeOffset(now.Date.AddDays(minutes > 0 ? -lookback : -550), Ist);
        var url = $"{Origin}/instruments/historical/{token}/{interval}?from={QueryTime(start)}&to={QueryTime(now)}";
        var rows = new SortedDictionary<DateTimeOffset, Bar>();
        var invalid = 0;
        try
        {
            await WaitForKite(HistoryGate, ct);
            var history = await GetDataAsync(http, url, auth, ct, MaxJsonBytes);
            var candles = Property(history, "candles");
            if (candles.ValueKind != JsonValueKind.Array) throw Unavailable();
            foreach (var row in candles.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is not (6 or 7)
                    || row[0].ValueKind != JsonValueKind.String || !TryBarStart(row[0].GetString()!, out var timestamp))
                {
                    invalid++;
                    continue;
                }
                var at = timestamp.ToOffset(Ist);
                var date = DateOnly.FromDateTime(at.Date);
                var session = sessions.GetValueOrDefault(date);
                if (at < start || at > now || session?.IsTradingDay == false) continue;
                if (minutes > 0)
                {
                    if (future != null && (row[5].ValueKind != JsonValueKind.Number
                        || !row[5].TryGetInt64(out var volume) || volume <= 0)) continue;
                    var end = at.AddMinutes(minutes);
                    var sinceOpen = at.TimeOfDay - (session?.OpenTime?.ToTimeSpan() ?? TimeSpan.Zero);
                    if (end > now || end.Date != at.Date || sinceOpen < TimeSpan.Zero ||
                        sinceOpen.Ticks % TimeSpan.FromMinutes(minutes).Ticks != 0 ||
                        session?.CloseTime < TimeOnly.FromDateTime(end.DateTime)) continue;
                }
                else if (at.Date == now.Date && (session?.CloseTime is not TimeOnly close
                    || date.ToDateTime(close).AddMinutes(15) > now.DateTime)) continue;
                try
                {
                    var open = Price(row[1]);
                    var high = Price(row[2]);
                    var low = Price(row[3]);
                    var last = Price(row[4]);
                    if (low > Math.Min(open, last) || high < Math.Max(open, last)) throw Unavailable();
                    var key = minutes > 0 ? at : new DateTimeOffset(at.Date, Ist);
                    if (!rows.TryAdd(key, new(at, high, low, last, open))) invalid++;
                }
                catch (KiteCandleException) { invalid++; }
            }
        }
        catch (Exception ex) when (IsDataFailure(ex, ct))
        {
            warnings.Add($"Zerodha {label} history request failed. Other data is shown where available.");
            return [];
        }
        if (invalid > 0) warnings.Add($"{invalid} invalid or duplicate {label} candles excluded.");
        if (rows.Count == 0) warnings.Add($"No completed {label} candles available from Zerodha.");
        return rows.Values.ToList();
    }
}
