using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarketEdge.Api.Services;

public sealed record VerifiedExchangeSession(string Market, DateOnly Date, DateTimeOffset Open,
    DateTimeOffset Close, string Source);

public interface IOfficialExchangeCalendar
{
    Task<IReadOnlyList<VerifiedExchangeSession>> ReadAsync(string market, DateOnly from, DateOnly through,
        CancellationToken ct);
}

public sealed class OfficialExchangeCalendar(HttpClient http) : IOfficialExchangeCalendar
{
    private const string NseHolidays = "https://www.nseindia.com/api/holiday-master?type=trading";
    private const string NseHours = "https://www.nseindia.com/static/market-data/market-timings";
    private const string NyseCalendar = "https://www.nyse.com/trade/hours-calendars";
    private const int MaxBytes = 2 * 1024 * 1024;
    private const string Weekday = "(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)";
    private const string Month = "(?:January|February|March|April|May|June|July|August|September|October|November|December)";
    private const string FullDate = Weekday + @", " + Month + @" \d{1,2}, \d{4}";
    private const string Clock = @"\d{1,2}:\d{2} [ap]\.m\.";
    private static readonly CultureInfo English = CultureInfo.InvariantCulture;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly string[] NyseHolidays =
    [
        "New Year's Day", "Martin Luther King, Jr. Day", "Washington's Birthday", "Good Friday",
        "Memorial Day", "Juneteenth National Independence Day", "Independence Day", "Labor Day",
        "Thanksgiving Day", "Christmas Day"
    ];

    public async Task<IReadOnlyList<VerifiedExchangeSession>> ReadAsync(string market, DateOnly from,
        DateOnly through, CancellationToken ct)
    {
        if (market is not ("india" or "us"))
            throw new PortfolioError(400, "Choose India or US.");
        if (from == default || through < from || through.DayNumber - from.DayNumber > 366)
            throw new PortfolioError(400, "Supply an inclusive exchange-local date range of at most 367 days.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var calendar = market == "india"
                ? ReadNse(await FetchAsync(NseHolidays, true, deadline.Token),
                    await FetchAsync(NseHours, false, deadline.Token), from, through)
                : ReadNyse(await FetchAsync(NyseCalendar, false, deadline.Token), from, through);
            deadline.Token.ThrowIfCancellationRequested();
            return calendar;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                                   or JsonException or FormatException or RegexMatchTimeoutException
                                   or DecoderFallbackException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw Unavailable(market, "Published calendar and cash-equity session hours could not be verified.");
        }
    }

    private async Task<string> FetchAsync(string url, bool json, CancellationToken ct)
    {
        var original = new Uri(url);
        var target = original;
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; MarketEdgeCalendar/1.0)");
            request.Headers.Accept.ParseAdd(json ? "application/json" : "text/html");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var final = response.RequestMessage?.RequestUri ?? target;
            if (!AllowedSource(original, final))
                throw new HttpRequestException("Unexpected official source redirect.");
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= 2 || response.Headers.Location is not { } location
                    || !Uri.TryCreate(final, location, out var next) || !AllowedSource(original, next))
                    throw new HttpRequestException("Unexpected official source redirect.");
                target = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not null && !(json ? type == "application/json" : type == "text/html"))
                throw new HttpRequestException("Unexpected official source content type.");
            if (response.Content.Headers.ContentLength is > MaxBytes)
                throw new HttpRequestException("Official source is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) != 0)
            {
                if (bytes.Length + read > MaxBytes)
                    throw new HttpRequestException("Official source is too large.");
                bytes.Write(buffer, 0, read);
            }
            if (bytes.Length == 0) throw new HttpRequestException("Empty official source.");
            return new UTF8Encoding(false, true).GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF');
        }
    }

    // NSE's published .com links currently redirect to its .in host, retaining their exact paths.
    private static bool AllowedSource(Uri original, Uri target) => target == original
        || original.Host == "www.nseindia.com" && target.Host == "www.nseindia.in"
        && target.Scheme == "https" && target.IsDefaultPort && target.UserInfo.Length == 0
        && target.Fragment.Length == 0 && target.PathAndQuery == original.PathAndQuery;

    private static IReadOnlyList<VerifiedExchangeSession> ReadNse(string payload, string hours,
        DateOnly from, DateOnly through)
    {
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        Require(UniqueObject(root) && root.TryGetProperty("CM", out var cm) && cm.ValueKind == JsonValueKind.Array,
            "india");
        var holidays = new Dictionary<DateOnly, string>();
        var serials = new Dictionary<int, List<int>>();
        var numberedRows = 0;
        foreach (var row in root.GetProperty("CM").EnumerateArray())
        {
            Require(UniqueObject(row), "india");
            Require(row.TryGetProperty("tradingDate", out var date) && date.ValueKind == JsonValueKind.String
                    && DateOnly.TryParseExact(date.GetString(), "dd-MMM-yyyy", English,
                        DateTimeStyles.None, out _), "india");
            var day = DateOnly.ParseExact(date.GetString()!, "dd-MMM-yyyy", English);
            Require(row.TryGetProperty("description", out var description)
                    && description.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(description.GetString()), "india");
            Require(holidays.TryAdd(day, description.GetString()!), "india");
            if (row.TryGetProperty("Sr_no", out var serial))
            {
                Require(serial.ValueKind == JsonValueKind.Number && serial.TryGetInt32(out var number) && number > 0,
                    "india");
                if (!serials.TryGetValue(day.Year, out var numbers))
                    serials.Add(day.Year, numbers = []);
                numbers.Add(serial.GetInt32());
                numberedRows++;
            }
            if (row.TryGetProperty("weekDay", out var weekday))
                Require(weekday.ValueKind == JsonValueKind.String
                        && weekday.GetString() == day.DayOfWeek.ToString(), "india");
            foreach (var field in new[] { "morning_session", "evening_session" })
                if (row.TryGetProperty(field, out var session))
                    Require(session.ValueKind == JsonValueKind.Null, "india",
                        "A published special cash-equity session has unverified hours.");
            if (day >= from && day <= through
                && Matches(description.GetString()!, @"\*|\b(?:muhurat|laxmi|lakshmi|special|session|early|extended)\b").Count != 0)
                throw Unavailable("india", "A published special cash-equity session has unverified hours.");
        }
        Require(numberedRows == 0 || numberedRows == holidays.Count, "india");
        foreach (var numbers in serials.Values)
            Require(numbers.Order().SequenceEqual(Enumerable.Range(1, numbers.Count)), "india",
                "The published cash-equity holiday rows are incomplete or duplicated.");
        for (var year = from.Year; year <= through.Year; year++)
        {
            // The CM feed is a rolling publication, not a calendar for arbitrary requested years.
            Require(holidays.Keys.Count(d => d.Year == year) is >= 10 and <= 80
                    && holidays.ContainsKey(new DateOnly(year, 1, 26))
                    && holidays.ContainsKey(new DateOnly(year, 8, 15))
                    && holidays.ContainsKey(new DateOnly(year, 10, 2))
                    && holidays.ContainsKey(new DateOnly(year, 12, 25)), "india",
                $"No complete published cash-equity holiday calendar is available for {year}.");
        }

        var candidates = Tables(CleanHtml(hours))
            .Where(t => Matches(Text(t.Value), @"Normal\s*/\s*Odd[ -]lot\s+market\s+Open").Count != 0).ToArray();
        Require(candidates.Length == 1, "india");
        var rows = Rows(candidates[0].Value, "india");
        TimeOnly ReadHour(string action)
        {
            var found = rows.Where(r => r.Length == 2 &&
                Matches(r[0], @"^Normal\s*/\s*Odd[ -]lot\s+market\s+" + action + "$").Count == 1).ToArray();
            Require(found.Length == 1 && Matches(found[0][1], @"^\d{2}:\d{2} hrs$").Count == 1, "india");
            return TimeOnly.ParseExact(found[0][1][..5], "HH:mm", English);
        }
        var open = ReadHour("Open");
        var close = ReadHour("Close");
        Require(open == new TimeOnly(9, 15) && close == new TimeOnly(15, 30), "india",
            "Published normal cash-equity hours have changed and need review.");
        return Build("india", from, through, holidays.Keys.ToHashSet(), [], open, close,
            "Asia/Kolkata", NseHolidays + ";cash-hours=" + NseHours);
    }

    private static IReadOnlyList<VerifiedExchangeSession> ReadNyse(string html, DateOnly from, DateOnly through)
    {
        var page = CleanHtml(html);
        var candidates = Tables(page).Where(t => Rows(t.Value, "us").FirstOrDefault()?.FirstOrDefault() == "Holiday")
            .ToArray();
        Require(candidates.Length == 1, "us");
        var table = candidates[0];
        var rows = Rows(table.Value, "us");
        Require(rows.Length == NyseHolidays.Length + 1 && rows[0].Length is >= 2 and <= 6, "us");
        var years = new List<int>();
        foreach (var cell in rows[0].Skip(1))
        {
            Require(Matches(cell, @"^20\d{2}$").Count == 1, "us");
            var year = int.Parse(cell, English);
            Require(!years.Contains(year) && (years.Count == 0 || year == years[^1] + 1), "us");
            years.Add(year);
        }
        for (var year = from.Year; year <= through.Year; year++)
            Require(years.Contains(year), "us", $"No published cash-equity holiday calendar is available for {year}.");

        var holidays = new HashSet<DateOnly>();
        var byName = new Dictionary<(int Year, string Name), DateOnly>();
        var markers = new Dictionary<string, HashSet<int>>();
        var noNewYear = new Dictionary<int, string>();
        for (var i = 1; i < rows.Length; i++)
        {
            var row = rows[i];
            Require(row.Length == years.Count + 1 && row[0] == NyseHolidays[i - 1], "us");
            for (var column = 1; column < row.Length; column++)
            {
                var year = years[column - 1];
                var match = Match(row[column], @"^(?<day>" + Weekday + @", " + Month
                    + @" \d{1,2})(?: \((?<observed>[^()]+) observed\))?\s*(?<marker>\*{1,8})?$");
                var stars = Match(row[column], @"(?<marker>\*{1,8})$").Groups["marker"].Value;
                if (stars.Length != 0)
                {
                    if (!markers.TryGetValue(stars, out var referenced))
                        markers.Add(stars, referenced = []);
                    referenced.Add(year);
                }
                if (row[column] is "-*" or "- *")
                {
                    Require(i == 1 && noNewYear.TryAdd(year, stars), "us");
                    continue;
                }
                Require(match.Success, "us");
                if (match.Groups["observed"].Success)
                    Require(match.Groups["observed"].Value == row[0], "us");
                var day = ParseFullDate(match.Groups["day"].Value + ", " + year, "us");
                Require(!Weekend(day) && holidays.Add(day) && byName.TryAdd((year, row[0]), day), "us");
            }
        }

        var visible = Text(page);
        var cash = Match(visible, @"\bTrading Hours NYSE Tape A (?<section>.*?) Tapes B & C\b");
        Require(cash.Success, "us");
        var core = Matches(cash.Groups["section"].Value,
            @"Core Trading Session: (?<open>" + Clock + @") to (?<close>" + Clock + @") ET");
        Require(core.Count == 1, "us");
        var open = ParseClock(core[0].Groups["open"].Value);
        var close = ParseClock(core[0].Groups["close"].Value);
        Require(open == new TimeOnly(9, 30) && close == new TimeOnly(16, 0), "us",
            "Published normal cash-equity hours have changed and need review.");

        var afterTable = Text(page[(table.Index + table.Length)..]);
        var hoursAt = afterTable.IndexOf("Trading Hours", StringComparison.Ordinal);
        Require(hoursAt >= 0, "us");
        var notes = afterTable[..hoursAt].Trim();
        var noteStarts = Matches(notes, @"(?<!\*)\*{1,8}(?!\*) ");
        Require(noteStarts.Count == markers.Count && noteStarts.Count > 0 && noteStarts[0].Index == 0, "us");
        var early = new Dictionary<DateOnly, TimeOnly>();
        var seen = new HashSet<string>();
        for (var i = 0; i < noteStarts.Count; i++)
        {
            var start = noteStarts[i];
            var marker = start.Value.Trim();
            Require(markers.ContainsKey(marker) && seen.Add(marker), "us");
            var end = i + 1 == noteStarts.Count ? notes.Length : noteStarts[i + 1].Index;
            var note = notes[(start.Index + start.Length)..end].Trim();
            var noHoliday = Match(note, @"^Because the holiday falls on (?<date>" + FullDate
                + @"), no New Year's Day holiday is observed\.$");
            if (noHoliday.Success)
            {
                var day = ParseFullDate(noHoliday.Groups["date"].Value, "us");
                Require(day is { Month: 1, Day: 1, DayOfWeek: DayOfWeek.Saturday }
                        && noNewYear.TryGetValue(day.Year, out var missingMarker) && missingMarker == marker
                        && markers[marker].SetEquals([day.Year]), "us");
                noNewYear.Remove(day.Year);
                continue;
            }

            var earlyNote = Match(note, @"^Each market will close early at (?<close>" + Clock
                + @") \(1:15 p\.m\. for eligible options\) on (?<dates>.*?)\."
                + @" NYSE American Equities, NYSE Arca Equities, NYSE National, and NYSE Texas"
                + @" late trading sessions will close at 5:00 p\.m\. All times are Eastern Time\.$");
            Require(earlyNote.Success, "us", "A published special cash-equity session has unverified hours.");
            var earlyClose = ParseClock(earlyNote.Groups["close"].Value);
            Require(earlyClose > open && earlyClose < close, "us");
            var dateList = earlyNote.Groups["dates"].Value;
            var dates = Matches(dateList, FullDate);
            var remainder = Regex.Replace(dateList, FullDate, "", RegexOptions.CultureInvariant, RegexTimeout)
                .Replace("(the day after Thanksgiving)", "", StringComparison.Ordinal).Trim();
            Require(dates.Count > 0 && Matches(remainder, @"^(?:,\s*(?:and\s*)?|and\s*)*$").Count == 1, "us");
            var noteYears = new HashSet<int>();
            foreach (Match date in dates)
            {
                var day = ParseFullDate(date.Value, "us");
                Require(years.Contains(day.Year) && !Weekend(day) && !holidays.Contains(day)
                        && early.TryAdd(day, earlyClose), "us");
                noteYears.Add(day.Year);
            }
            Require(markers[marker].SetEquals(noteYears), "us");
        }
        Require(noNewYear.Count == 0, "us");
        foreach (var year in years)
        {
            // These are completeness checks on the footnotes, never synthesized early-close rows.
            foreach (var expected in new[]
                     {
                         byName[(year, "Thanksgiving Day")].AddDays(1),
                         new DateOnly(year, 12, 24), new DateOnly(year, 7, 3)
                     })
                if (!Weekend(expected) && !holidays.Contains(expected))
                    Require(early.ContainsKey(expected), "us", "Published early-close information is incomplete.");
        }
        return Build("us", from, through, holidays, early, open, close, "America/New_York", NyseCalendar);
    }

    private static IReadOnlyList<VerifiedExchangeSession> Build(string market, DateOnly from, DateOnly through,
        HashSet<DateOnly> holidays, Dictionary<DateOnly, TimeOnly> early, TimeOnly open, TimeOnly close,
        string timeZone, string source)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        var result = new List<VerifiedExchangeSession>();
        DateTimeOffset At(DateOnly day, TimeOnly time)
        {
            var local = day.ToDateTime(time, DateTimeKind.Unspecified);
            Require(!zone.IsInvalidTime(local) && !zone.IsAmbiguousTime(local), market);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }
        for (var number = from.DayNumber; number <= through.DayNumber; number++)
        {
            var day = DateOnly.FromDayNumber(number);
            if (!Weekend(day) && !holidays.Contains(day))
                result.Add(new(market, day, At(day, open),
                    At(day, early.GetValueOrDefault(day, close)), source));
        }
        return result;
    }

    private static bool UniqueObject(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count()
        == value.EnumerateObject().Count();

    private static bool Weekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    private static DateOnly ParseFullDate(string value, string market)
    {
        Require(DateOnly.TryParseExact(value, "dddd, MMMM d, yyyy", English, DateTimeStyles.None, out var date)
                && value == date.ToString("dddd, MMMM d, yyyy", English), market);
        return date;
    }

    private static TimeOnly ParseClock(string value) =>
        TimeOnly.ParseExact(value.Replace("a.m.", "AM", StringComparison.Ordinal)
            .Replace("p.m.", "PM", StringComparison.Ordinal), "h:mm tt", English);

    // Bounded, fail-closed readers for the publishers' server-rendered tables; no script execution.
    private static string CleanHtml(string value) => Regex.Replace(value,
        @"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>", " ",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);

    private static string Text(string value) => Regex.Replace(WebUtility.HtmlDecode(
            Regex.Replace(value, "<[^>]*>", " ", RegexOptions.CultureInvariant, RegexTimeout)),
        @"\s+", " ", RegexOptions.CultureInvariant, RegexTimeout).Trim()
        .Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u2013', '-').Replace('\u2014', '-');

    private static MatchCollection Tables(string html) => Matches(html, @"<table\b[^>]*>.*?</table\s*>");

    private static string[][] Rows(string table, string market)
    {
        Require(Matches(table, @"<table\b").Count == 1, market);
        var rows = Matches(table, @"<tr\b[^>]*>(?<cells>.*?)</tr\s*>");
        Require(rows.Count == Matches(table, @"<tr\b").Count
                && rows.Count == Matches(table, @"</tr\s*>").Count, market);
        return rows.Select(row =>
        {
            var body = row.Groups["cells"].Value;
            var cells = Matches(body, @"<(?<tag>th|td)\b[^>]*>(?<text>.*?)</\k<tag>\s*>");
            Require(cells.Count > 0 && cells.Count == Matches(body, @"<t[hd]\b").Count
                    && cells.Count == Matches(body, @"</t[hd]\s*>").Count
                    && Matches(body, @"\b(?:rowspan|colspan)\s*=").Count == 0, market);
            return cells.Select(c => Text(c.Groups["text"].Value)).ToArray();
        }).ToArray();
    }

    private static Match Match(string value, string pattern) =>
        Regex.Match(value, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);

    private static MatchCollection Matches(string value, string pattern) =>
        Regex.Matches(value, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);

    private static void Require(bool condition, string market, string? message = null)
    {
        if (!condition) throw Unavailable(market, message ?? "Published calendar and cash-equity session hours could not be verified.");
    }

    private static PortfolioError Unavailable(string market, string message) =>
        new(503, $"Official {(market == "india" ? "NSE" : "NYSE")} calendar unavailable. {message} No sessions were imported.");
}
