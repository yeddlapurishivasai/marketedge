using System.Net;
using System.Text;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class OfficialExchangeCalendarTests
{
    private const string NseHolidaysUrl = "https://www.nseindia.com/api/holiday-master?type=trading";
    private const string NseHoursUrl = "https://www.nseindia.com/static/market-data/market-timings";
    private const string NyseUrl = "https://www.nyse.com/trade/hours-calendars";
    private const string PrivateCanary = "private-upstream-content-must-not-leak";

    // CM rows and NYSE table/footnotes transcribed from the official publications, not calculated holidays.
    private const string NseHolidays = """
        {"FO":[],"CM":[
          {"tradingDate":"15-Jan-2026","description":"Municipal Corporation Election - Maharashtra"},
          {"tradingDate":"26-Jan-2026","description":"Republic Day"},
          {"tradingDate":"15-Feb-2026","description":"Mahashivratri"},
          {"tradingDate":"03-Mar-2026","description":"Holi"},
          {"tradingDate":"21-Mar-2026","description":"Id-Ul-Fitr (Ramadan Eid)"},
          {"tradingDate":"26-Mar-2026","description":"Shri Ram Navami"},
          {"tradingDate":"31-Mar-2026","description":"Shri Mahavir Jayanti"},
          {"tradingDate":"03-Apr-2026","description":"Good Friday"},
          {"tradingDate":"14-Apr-2026","description":"Dr. Baba Saheb Ambedkar Jayanti"},
          {"tradingDate":"01-May-2026","description":"Maharashtra Day"},
          {"tradingDate":"28-May-2026","description":"Bakri Id"},
          {"tradingDate":"26-Jun-2026","description":"Muharram"},
          {"tradingDate":"15-Aug-2026","description":"Independence Day"},
          {"tradingDate":"14-Sep-2026","description":"Ganesh Chaturthi"},
          {"tradingDate":"02-Oct-2026","description":"Mahatma Gandhi Jayanti"},
          {"tradingDate":"20-Oct-2026","description":"Dussehra"},
          {"tradingDate":"08-Nov-2026","description":"Diwali Laxmi Pujan*"},
          {"tradingDate":"10-Nov-2026","description":"Diwali-Balipratipada"},
          {"tradingDate":"24-Nov-2026","description":"Prakash Gurpurb Sri Guru Nanak Dev"},
          {"tradingDate":"25-Dec-2026","description":"Christmas","weekDay":"Friday",
           "morning_session":null,"evening_session":null}
        ]}
        """;

    private const string NseHours = """
        <html><script>Normal / Odd lot market Open 00:01</script><style>.unused{}</style>
        <h3>Capital Market</h3><h4>Equities</h4>
        <table><thead><tr><th>Trading sessions</th><th>Time</th></tr></thead><tbody>
        <tr><td>T+0 Market Open Time</td><td>09:15 hrs</td></tr>
        <tr><td>Normal / Odd lot market Open</td><td>09:15 hrs</td></tr>
        <tr><td>T+0 Market Close Time</td><td>13:30 hrs</td></tr>
        <tr><td>Normal / Odd lot market Close</td><td>15:30 hrs</td></tr>
        <tr><td>Closing session Close</td><td>16:00 hrs</td></tr>
        </tbody></table>
        <p>On account of Diwali Laxmi Pujan Muhurat trading shall be conducted,
        the market timings for the same shall be notified subsequently through a separate circular.</p></html>
        """;

    private const string NyseTable = """
        <table class="table-data"><thead><tr><th>Holiday</th><th>2026</th><th>2027</th><th>2028</th></tr></thead><tbody>
        <tr><th>New Year’s Day</th><td>Thursday, January 1</td><td>Friday, January 1</td><td>—*</td></tr>
        <tr><th>Martin Luther King, Jr. Day</th><td>Monday, January 19</td><td>Monday, January 18</td><td>Monday, January 17</td></tr>
        <tr><th>Washington&#x27;s Birthday</th><td>Monday, February 16</td><td>Monday, February 15</td><td>Monday, February 21</td></tr>
        <tr><th>Good Friday</th><td>Friday, April 3</td><td>Friday, March 26</td><td>Friday, April 14</td></tr>
        <tr><th>Memorial Day</th><td>Monday, May 25</td><td>Monday, May 31</td><td>Monday, May 29</td></tr>
        <tr><th>Juneteenth National Independence Day</th><td>Friday, June 19</td><td>Friday, June 18 (Juneteenth National Independence Day observed)</td><td>Monday, June 19</td></tr>
        <tr><th>Independence Day</th><td>Friday, July 3 (Independence Day observed) </td><td>Monday, July 5 (Independence Day observed) </td><td>Tuesday, July 4**</td></tr>
        <tr><th>Labor Day</th><td>Monday, September 7</td><td>Monday, September 6</td><td>Monday, September 4</td></tr>
        <tr><th>Thanksgiving Day</th><td>Thursday, November 26***</td><td>Thursday, November 25***</td><td>Thursday, November 23*** </td></tr>
        <tr><th>Christmas Day</th><td>Friday, December 25****</td><td>Friday, December 24 (Christmas Day observed)</td><td>Monday, December 25</td></tr>
        </tbody></table>
        """;

    private const string NyseNotes = """
        <p><span>* Because the holiday falls on Saturday, January 1, 2028, no New Year’s Day holiday is observed.</span></p>
        <p><span>** Each market will close early at 1:00 p.m. (1:15 p.m. for eligible options) on Monday, July 3, 2028. NYSE American Equities, NYSE Arca Equities, NYSE National, and NYSE Texas late trading sessions will close at 5:00 p.m. All times are Eastern Time.</span></p>
        <p><span>*** Each market will close early at 1:00 p.m. (1:15 p.m. for eligible options) on Friday, November 27, 2026, Friday, November 26, 2027, and Friday, November 24, 2028 (the day after Thanksgiving). NYSE American Equities, NYSE Arca Equities, NYSE National, and NYSE Texas late trading sessions will close at 5:00 p.m. All times are Eastern Time.</span></p>
        <p><span>**** Each market will close early at 1:00 p.m. (1:15 p.m. for eligible options) on Thursday, December 24, 2026. NYSE American Equities, NYSE Arca Equities, NYSE National, and NYSE Texas late trading sessions will close at 5:00 p.m. All times are Eastern Time.</span></p>
        """;

    private const string NyseHours = """
        <div id="trading-hours"></div><h3>Trading Hours</h3><button><span>NYSE</span></button>
        <h6><span>Tape A</span></h6><p><strong>Pre-Opening Session: 6:30 a.m. ET</strong></p>
        <p><strong>Core Trading Session: 9:30 a.m. to 4:00 p.m. ET</strong><br/>
        <span>9:30 a.m. ET - Core Open Auction</span></p>
        <h6>Tapes B &amp; C</h6><p>Core Trading Session: 9:30 a.m. to 4:00 p.m. ET</p>
        <h4>NYSE American Options</h4><p>Core Trading Session: 9:30 a.m. to 4:15 p.m. ET</p>
        """;

    private const string Nyse = "<html>" + NyseTable + NyseNotes + NyseHours + "</html>";

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Empty(request.RequestUri.UserInfo);
            Assert.Empty(request.RequestUri.Fragment);
            Assert.NotEmpty(request.Headers.UserAgent);
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            return respond(request, ct);
        }
    }

    private static HttpResponseMessage Reply(string body, bool json = false, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, json ? "application/json" : "text/html") };

    private static Handler Fixtures(string nse = NseHolidays, string hours = NseHours, string nyse = Nyse) =>
        new((request, _) => Task.FromResult(request.RequestUri!.AbsoluteUri switch
        {
            NseHolidaysUrl => Reply(nse, true),
            NseHoursUrl => Reply(hours),
            NyseUrl => Reply(nyse),
            _ => throw new InvalidOperationException("Unexpected network URL.")
        }));

    private static DateOnly Day(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd");

    private static Task<IReadOnlyList<VerifiedExchangeSession>> Read(HttpClient http, string market = "us",
        string from = "2026-12-24", string through = "2026-12-31", CancellationToken ct = default) =>
        new OfficialExchangeCalendar(http).ReadAsync(market, Day(from), Day(through), ct);

    private static async Task<PortfolioError> Fails(Func<Task<IReadOnlyList<VerifiedExchangeSession>>> read, int status = 503)
    {
        var error = await Assert.ThrowsAsync<PortfolioError>(read);
        Assert.Equal(status, error.Status);
        Assert.DoesNotContain(PrivateCanary, error.Message);
        return error;
    }

    [Fact]
    public async Task NseUsesOnlyPublishedCashHolidaysAndHoursWithIstAndBoundedSource()
    {
        var handler = Fixtures();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://unused.invalid") };
        var rows = await Read(http, "india", "2026-12-24", "2026-12-28");
        Assert.Equal([NseHolidaysUrl, NseHoursUrl], handler.Urls);
        Assert.Equal([Day("2026-12-24"), Day("2026-12-28")], rows.Select(r => r.Date));
        Assert.All(rows, row =>
        {
            Assert.Equal("india", row.Market);
            Assert.Equal(TimeSpan.FromHours(5.5), row.Open.Offset);
            Assert.Equal(new TimeOnly(9, 15), TimeOnly.FromDateTime(row.Open.DateTime));
            Assert.Equal(new TimeOnly(15, 30), TimeOnly.FromDateTime(row.Close.DateTime));
            Assert.Equal(row.Date, DateOnly.FromDateTime(row.Close.DateTime));
            Assert.Equal(NseHolidaysUrl + ";cash-hours=" + NseHoursUrl, row.Source);
            Assert.InRange(row.Source.Length, 1, 200);
        });
        Assert.Empty(http.DefaultRequestHeaders);
    }

    [Fact]
    public async Task NseHonorsPublishedUnscheduledElectionHolidayRatherThanAComputedHolidayList()
    {
        using var http = new HttpClient(Fixtures());
        var rows = await Read(http, "india", "2026-01-14", "2026-01-16");
        Assert.Equal([Day("2026-01-14"), Day("2026-01-16")], rows.Select(r => r.Date));
    }

    [Fact]
    public async Task NyseHonorsChristmasEveAndThanksgivingEarlyCloseNotOptionsOrLateSessionHours()
    {
        var handler = Fixtures();
        using var http = new HttpClient(handler);
        var rows = await Read(http, from: "2026-11-25", through: "2026-12-28");
        Assert.Equal([NyseUrl], handler.Urls);
        Assert.DoesNotContain(rows, r => r.Date == Day("2026-11-26") || r.Date == Day("2026-12-25"));
        Assert.DoesNotContain(rows, r => r.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        foreach (var date in new[] { "2026-11-27", "2026-12-24" })
        {
            var row = Assert.Single(rows, r => r.Date == Day(date));
            Assert.Equal(TimeSpan.FromHours(-5), row.Close.Offset);
            Assert.Equal(18, row.Close.UtcDateTime.Hour);
            Assert.Equal(new TimeOnly(13, 0), TimeOnly.FromDateTime(row.Close.DateTime));
        }
        Assert.All(rows.Where(r => r.Date != Day("2026-11-27") && r.Date != Day("2026-12-24")), row =>
            Assert.Equal(new TimeOnly(16, 0), TimeOnly.FromDateTime(row.Close.DateTime)));
        Assert.All(rows, row =>
        {
            Assert.Equal("us", row.Market);
            Assert.Equal(new TimeOnly(9, 30), TimeOnly.FromDateTime(row.Open.DateTime));
            Assert.Equal(NyseUrl, row.Source);
            Assert.InRange(row.Source.Length, 1, 200);
        });
    }

    [Theory]
    [InlineData("2026-03-06", "2026-03-09", -5, -4)]
    [InlineData("2026-10-30", "2026-11-02", -4, -5)]
    public async Task NyseConvertsExchangeLocalSessionAcrossBothDstTransitions(string from, string through,
        int before, int after)
    {
        using var http = new HttpClient(Fixtures());
        var rows = await Read(http, from: from, through: through);
        Assert.Equal(2, rows.Count);
        Assert.Equal(TimeSpan.FromHours(before), rows[0].Open.Offset);
        Assert.Equal(TimeSpan.FromHours(after), rows[1].Open.Offset);
        Assert.Equal(rows[0].Open.Offset, rows[0].Close.Offset);
        Assert.Equal(rows[1].Open.Offset, rows[1].Close.Offset);
    }

    [Fact]
    public async Task NyseReadsPublishedFutureColumnsAndExplicitNoNewYearObservation()
    {
        using var http = new HttpClient(Fixtures());
        var rows = await Read(http, from: "2027-12-24", through: "2028-07-04");
        Assert.DoesNotContain(rows, r => r.Date == Day("2027-12-24") || r.Date == Day("2028-07-04"));
        Assert.Contains(rows, r => r.Date == Day("2027-12-31"));
        Assert.Contains(rows, r => r.Date == Day("2028-01-03"));
        var early = Assert.Single(rows, r => r.Date == Day("2028-07-03"));
        Assert.Equal(new DateTimeOffset(2028, 7, 3, 13, 0, 0, TimeSpan.FromHours(-4)), early.Close);
    }

    [Theory]
    [InlineData("2026-07-03")]
    [InlineData("2027-06-18")]
    [InlineData("2027-07-05")]
    [InlineData("2027-12-24")]
    public async Task NyseObservedHolidayNeverBecomesASession(string day)
    {
        using var http = new HttpClient(Fixtures());
        Assert.Empty(await Read(http, from: day, through: day));
    }

    [Theory]
    [InlineData("india", "2027-01-01", "2027-01-05")]
    [InlineData("india", "2026-12-30", "2027-01-04")]
    [InlineData("india", "2025-12-31", "2026-01-02")]
    [InlineData("us", "2029-01-01", "2029-01-05")]
    [InlineData("us", "2028-12-29", "2029-01-02")]
    [InlineData("us", "2025-12-31", "2026-01-02")]
    public async Task NeverReturnsPartialRangeOrInventsAnUnpublishedYear(string market, string from, string through)
    {
        using var http = new HttpClient(Fixtures());
        var error = await Fails(() => Read(http, market, from, through));
        Assert.Contains("published", error.Message);
    }

    [Theory]
    [InlineData("NSE", "2026-01-01", "2026-01-02")]
    [InlineData("US", "2026-01-01", "2026-01-02")]
    [InlineData("", "2026-01-01", "2026-01-02")]
    [InlineData("us", "2026-01-02", "2026-01-01")]
    [InlineData("us", "2026-01-01", "2027-01-03")]
    [InlineData("us", "0001-01-01", "0001-01-02")]
    public async Task InvalidInputFailsBeforeAnyHttp(string market, string from, string through)
    {
        var handler = Fixtures();
        using var http = new HttpClient(handler);
        await Fails(() => Read(http, market, from, through), 400);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AllowsExact367DayInclusiveBound()
    {
        using var http = new HttpClient(Fixtures());
        var rows = await Read(http, from: "2026-01-01", through: "2027-01-02");
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.InRange(row.Date.DayNumber, Day("2026-01-01").DayNumber, Day("2027-01-02").DayNumber));
    }

    [Fact]
    public async Task NseRefusesUnhandledMuhuratEvenWhenItFallsOnAWeekend()
    {
        using var http = new HttpClient(Fixtures());
        var error = await Fails(() => Read(http, "india", "2026-11-08", "2026-11-08"));
        Assert.Contains("special", error.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"CM":[]}""")]
    [InlineData("""{"CM":{},"FO":[]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","description":"Christmas"}]}""")]
    [InlineData("""{"CM":[{"tradingDate":"not-a-date","description":"Holiday"}]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","description":"Christmas"},{"tradingDate":"25-Dec-2026","description":"Christmas"}]}""")]
    [InlineData("""{"CM":[],"CM":[]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","tradingDate":"24-Dec-2026","description":"Christmas"}]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","description":null}]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","description":"Christmas","weekDay":"Thursday"}]}""")]
    [InlineData("""{"CM":[{"tradingDate":"25-Dec-2026","description":"Christmas","morning_session":"Open"}]}""")]
    [InlineData("""{"CM":[null]}""")]
    [InlineData("""["CM"]""")]
    [InlineData("""{"CM":""")]
    public async Task NseRejectsMalformedDuplicateOrIncompleteHolidayPublications(string payload)
    {
        using var http = new HttpClient(Fixtures(nse: payload));
        await Fails(() => Read(http, "india"));
    }

    [Theory]
    [InlineData("15-Aug-2026", "16-Aug-2026")]
    [InlineData("Christmas", "")]
    [InlineData("25-Dec-2026", "25-Dec-2027")]
    public async Task NseRequiresFullYearAnchorsAndNonemptyDescriptions(string before, string after)
    {
        using var http = new HttpClient(Fixtures(nse: NseHolidays.Replace(before, after, StringComparison.Ordinal)));
        await Fails(() => Read(http, "india"));
    }

    [Fact]
    public async Task NseValidatesPublishedSerialNumbersForMissingOrDuplicateHolidayRows()
    {
        var numbered = System.Text.Json.Nodes.JsonNode.Parse(NseHolidays)!;
        var rows = numbered["CM"]!.AsArray();
        for (var i = 0; i < rows.Count; i++) rows[i]!["Sr_no"] = i + 1;
        using (var http = new HttpClient(Fixtures(nse: numbered.ToJsonString())))
            Assert.NotEmpty(await Read(http, "india"));
        rows.RemoveAt(7);
        using (var http = new HttpClient(Fixtures(nse: numbered.ToJsonString())))
            await Fails(() => Read(http, "india"));
    }

    [Theory]
    [InlineData("15:30 hrs", "16:00 hrs")]
    [InlineData("09:15 hrs", "09:15 or 09:30 hrs")]
    [InlineData("Normal / Odd lot market Close", "Other market Close")]
    [InlineData("</tbody>", "<tr><td>Normal / Odd lot market Close</td><td>15:30 hrs</td></tr></tbody>")]
    [InlineData("</table>", "")]
    public async Task NseRejectsChangedMissingOrAmbiguousNormalCashHours(string before, string after)
    {
        using var http = new HttpClient(Fixtures(hours: NseHours.Replace(before, after, StringComparison.Ordinal)));
        await Fails(() => Read(http, "india"));
    }

    [Theory]
    [InlineData("<th>2027</th>", "<th>2026</th>")]
    [InlineData("<th>Christmas Day</th>", "<th>Unknown Holiday</th>")]
    [InlineData("Thursday, November 26***", "Thursday, November 26")]
    [InlineData("Thursday, December 24, 2026", "Friday, December 24, 2026")]
    [InlineData("Thursday, December 24, 2026", "Friday, December 25, 2026")]
    [InlineData("Thursday, December 24, 2026", "Friday, November 27, 2026")]
    [InlineData("Thursday, January 1</td>", "Friday, January 1</td>")]
    [InlineData("Friday, July 3 (Independence Day observed)", "Friday, July 3 (unverified)")]
    [InlineData("<td>Monday, September 7</td>", "<td>Monday, May 25</td>")]
    [InlineData("<td>Monday, September 7</td>", "<td>not-a-date</td>")]
    [InlineData("—*", "—")]
    [InlineData("no New Year’s Day holiday is observed.", "the holiday will be announced later.")]
    [InlineData("Each market will close early at 1:00 p.m.", "Each market will close early at 4:00 p.m.")]
    [InlineData("Each market will close early at 1:00 p.m.", "Each market will open late at 11:00 a.m.")]
    [InlineData("4:00 p.m. ET</strong>", "4:15 p.m. ET</strong>")]
    [InlineData("Tape A", "Other Market")]
    [InlineData("</tbody>", "<tr><th>Extra closure</th><td>Friday, April 3</td><td>Friday, March 26</td><td>Friday, April 14</td></tr></tbody>")]
    [InlineData("<th>Holiday</th>", "<th colspan=\"2\">Holiday</th>")]
    public async Task NyseRejectsMalformedAmbiguousIncompleteOrUnhandledPublications(string before, string after)
    {
        using var http = new HttpClient(Fixtures(nyse: Nyse.Replace(before, after, StringComparison.Ordinal)));
        await Fails(() => Read(http));
    }

    [Fact]
    public async Task NyseRequiresEarlyCloseFootnotesEvenWhenHolidayCellsStillParse()
    {
        using var http = new HttpClient(Fixtures(nyse: NyseTable + NyseHours));
        await Fails(() => Read(http));
    }

    [Fact]
    public async Task NyseRequiresThanksgivingEarlyCloseEvenIfItsMarkersAndNoteAreRemovedTogether()
    {
        var page = Nyse.Replace("*** ", "", StringComparison.Ordinal)
            .Replace("26***", "26", StringComparison.Ordinal)
            .Replace("25***", "25", StringComparison.Ordinal)
            .Replace("23***", "23", StringComparison.Ordinal);
        using var http = new HttpClient(Fixtures(nyse: page));
        await Fails(() => Read(http));
    }

    [Theory]
    [InlineData("us")]
    [InlineData("india")]
    public async Task HttpFailureIsSafe503WithoutUpstreamContent(string market)
    {
        using var http = new HttpClient(new Handler((_, _) =>
            Task.FromResult(Reply(PrivateCanary, status: HttpStatusCode.Forbidden))));
        await Fails(() => Read(http, market));
    }

    [Fact]
    public async Task NetworkExceptionIsSafe503WithoutExceptionDetails()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new HttpRequestException(PrivateCanary)));
        await Fails(() => Read(http));
    }

    [Fact]
    public async Task UpstreamTimeoutIsSafe503ButCallerCancellationPropagates()
    {
        using (var http = new HttpClient(new Handler((_, _) => throw new TaskCanceledException(PrivateCanary))))
            await Fails(() => Read(http));
        using var cancel = new CancellationTokenSource();
        using var cancelledHttp = new HttpClient(new Handler((_, ct) =>
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(cancelledHttp, ct: cancel.Token));
    }

    [Fact]
    public async Task RejectsOversizedPayloadWithOrWithoutContentLength()
    {
        foreach (var declared in new[] { false, true })
        {
            using var http = new HttpClient(new Handler((_, _) =>
            {
                var response = Reply(new string(' ', 2 * 1024 * 1024 + 1));
                if (!declared)
                {
                    response.Content.Dispose();
                    response.Content = new StreamContent(new UnseekableStream(new byte[2 * 1024 * 1024 + 1]));
                    Assert.Null(response.Content.Headers.ContentLength);
                }
                return Task.FromResult(response);
            }));
            await Fails(() => Read(http));
        }
    }

    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task AcceptsObservedOfficialNseDomainMigrationOnlyAtTheSamePublishedPathAndQuery()
    {
        using (var http = new HttpClient(new Handler((request, _) =>
               {
                   var json = request.RequestUri!.AbsoluteUri == NseHolidaysUrl;
                   var response = Reply(json ? NseHolidays : NseHours, json);
                   response.RequestMessage = new HttpRequestMessage(HttpMethod.Get,
                       request.RequestUri.AbsoluteUri.Replace("www.nseindia.com", "www.nseindia.in", StringComparison.Ordinal));
                   return Task.FromResult(response);
               })))
            Assert.NotEmpty(await Read(http, "india"));
        foreach (var target in new[]
                 {
                     "https://www.nseindia.in/api/holiday-master?type=settlement",
                     "http://www.nseindia.in/api/holiday-master?type=trading",
                     "https://www.nseindia.in:8443/api/holiday-master?type=trading",
                     "https://unrelated.invalid/api/holiday-master?type=trading"
                 })
        {
            using var http = new HttpClient(new Handler((_, _) =>
            {
                var response = Reply(NseHolidays, true);
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, target);
                return Task.FromResult(response);
            }));
            await Fails(() => Read(http, "india"));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task FollowsOnlyOfficialNseRedirectsWhenAutomaticRedirectsAreDisabled(HttpStatusCode status)
    {
        var handler = new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "www.nseindia.com")
            {
                var redirect = new HttpResponseMessage(status);
                redirect.Headers.Location = new Uri(uri.AbsoluteUri.Replace("www.nseindia.com", "www.nseindia.in",
                    StringComparison.Ordinal));
                return Task.FromResult(redirect);
            }
            Assert.Equal("www.nseindia.in", uri.Host);
            Assert.Equal("Mozilla/5.0 (compatible; MarketEdgeCalendar/1.0)", request.Headers.UserAgent.ToString());
            return Task.FromResult(uri.AbsolutePath == "/api/holiday-master" ? Reply(NseHolidays, true) : Reply(NseHours));
        });
        using var http = new HttpClient(handler);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MarketEdge-Calendar/1.0");
        Assert.NotEmpty(await Read(http, "india"));
        Assert.Equal(
        [
            NseHolidaysUrl, NseHolidaysUrl.Replace(".com", ".in", StringComparison.Ordinal),
            NseHoursUrl, NseHoursUrl.Replace(".com", ".in", StringComparison.Ordinal)
        ], handler.Urls);
    }

    [Theory]
    [InlineData("https://unrelated.invalid/api/holiday-master?type=trading")]
    [InlineData("http://www.nseindia.in/api/holiday-master?type=trading")]
    [InlineData("https://www.nseindia.in/api/holiday-master?type=settlement")]
    [InlineData("https://www.nseindia.in:8443/api/holiday-master?type=trading")]
    [InlineData("https://user@www.nseindia.in/api/holiday-master?type=trading")]
    [InlineData("https://www.nseindia.in/api/holiday-master?type=trading#fragment")]
    public async Task RejectsUnsafeRedirectBeforeSendingAnotherRequest(string target)
    {
        var handler = new Handler((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(target);
            return Task.FromResult(redirect);
        });
        using var http = new HttpClient(handler);
        await Fails(() => Read(http, "india"));
        Assert.Equal([NseHolidaysUrl], handler.Urls);
    }

    [Fact]
    public async Task RedirectLoopsAndMissingLocationsFailSafelyAndAreBounded()
    {
        foreach (var location in new[] { false, true })
        {
            var handler = new Handler((request, _) =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                if (location) redirect.Headers.Location = request.RequestUri;
                return Task.FromResult(redirect);
            });
            using var http = new HttpClient(handler);
            await Fails(() => Read(http, "india"));
            Assert.Equal(location ? 3 : 1, handler.Urls.Count);
        }
    }

    [Fact]
    public async Task RejectsUnexpectedRedirectContentTypeAndEmptyBody()
    {
        foreach (var kind in new[] { "redirect", "type", "empty", "bot" })
        {
            using var http = new HttpClient(new Handler((_, _) =>
            {
                var response = Reply(kind == "empty" ? "" : kind == "bot" ? "<html>Access denied</html>" : Nyse);
                if (kind == "redirect")
                    response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://unexpected.invalid/" + PrivateCanary);
                if (kind == "type")
                    response.Content.Headers.ContentType = new("application/pdf");
                return Task.FromResult(response);
            }));
            await Fails(() => Read(http));
        }
    }

    [Fact]
    public async Task DoesNotCacheAnEarlierSuccessfulPublicationOverAChangedOrFailedResponse()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) =>
            Task.FromResult(calls++ == 0 ? Reply(Nyse) : Reply(PrivateCanary, status: HttpStatusCode.ServiceUnavailable))));
        var provider = new OfficialExchangeCalendar(http);
        Assert.NotEmpty(await provider.ReadAsync("us", Day("2026-12-24"), Day("2026-12-31"), default));
        await Fails(() => provider.ReadAsync("us", Day("2026-12-24"), Day("2026-12-31"), default));
        Assert.Equal(2, calls);
    }
}
