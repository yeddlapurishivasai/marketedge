using System.Data;
using System.Data.Common;
using FluentAssertions;
using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Observation = MarketEdge.Api.Services.IndexPricingInputs.Observation;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class IndexPricingInputsTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 15, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 12, 15);
    private static readonly Observation Bill = new("INR91D", Day.AddDays(-6), Cutoff.UtcDateTime.AddDays(-5),
        6.1449m, "https://www.rbi.org.in/Scripts/BS_PressReleaseDisplay.aspx?prid=64155");
    private static readonly Observation Nifty = new("NIFTY50", Day.AddDays(-1), Cutoff.UtcDateTime.AddHours(-12),
        1.32m, "https://nsearchives.nseindia.com/content/indices/ind_close_all_14122026.csv");
    private static readonly Observation Sensex = new("SENSEX", Day.AddDays(-1), Nifty.CapturedAt,
        .89m, "https://www.bseindia.com/Downloads/AllIndices/AllIndices_14122026.csv");

    // Exercise EF's SQL Server unmapped-row materializer without opening any connection.
    private sealed class OfflineConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class OfflineReader(Observation[] rows) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (rows.Length == 0) throw new InvalidOperationException("Missing pricing table");
            var data = new DataTable();
            data.Columns.Add("Series", typeof(string));
            data.Columns.Add("ObservationDate", typeof(DateOnly));
            data.Columns.Add("CapturedAt", typeof(DateTime));
            data.Columns.Add("PercentValue", typeof(decimal));
            data.Columns.Add("SourceUrl", typeof(string));
            foreach (var row in rows)
                data.Rows.Add(row.Series, row.ObservationDate, row.CapturedAt, row.PercentValue, row.SourceUrl);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(data.CreateDataReader()));
        }
    }

    private static MarketEdgeDbContext History(params Observation[] rows) => new(
        new DbContextOptionsBuilder<MarketEdgeDbContext>().UseSqlServer("")
            .AddInterceptors(new OfflineConnection(), new OfflineReader(rows)).Options);

    [Fact]
    public async Task UsesOnlyKnownRevisionsAndConvertsEachOfficialPercentageToContinuous()
    {
        using var db = History(Bill, Sensex, Nifty,
            Nifty with { CapturedAt = Cutoff.UtcDateTime.AddTicks(1), PercentValue = 99 },
            Bill with { ObservationDate = Day.AddDays(1), PercentValue = 99 });
        var configured = new OptionsSettings
        {
            PricingOverrideIndex = "NIFTY50", PricingOverrideAsOf = Day.AddDays(-8),
            RiskFreeRate = .25m, DividendYield = .25m, CostPerLeg = 12m, EnableSpreadReferences = true
        };
        var nifty = await IndexPricingInputs.ResolveAsync(db, configured, "NIFTY50", Cutoff, default);
        var sensex = await IndexPricingInputs.ResolveAsync(db, configured, "SENSEX", Cutoff, default);
        nifty.RiskFreeRate.Should().BeApproximately(.06098304863m, .00000000001m);
        nifty.DividendYield.Should().BeApproximately(.01311363915m, .00000000001m);
        sensex.DividendYield.Should().BeApproximately(.00886062843m, .00000000001m);
        nifty.PricingAsOf.Should().Be(Bill.ObservationDate);
        nifty.CostPerLeg.Should().Be(12);
        nifty.EnableSpreadReferences.Should().BeTrue();
        configured.RiskFreeRate.Should().Be(.25m);
    }

    [Fact]
    public async Task MissingStaleWithdrawnAndWrongProvenanceNeverRevertToAnotherIndexOrAnEarlierRevision()
    {
        foreach (var rows in new Observation[][]
        {
            [], [Bill, Sensex], [Bill with { ObservationDate = Day.AddDays(-15) }, Nifty],
            [Bill with { SourceUrl = Bill.SourceUrl + "&repo=1" }, Nifty],
            [Bill, Nifty with { SourceUrl = Sensex.SourceUrl }],
            [Bill, Nifty, Nifty with { CapturedAt = Cutoff.UtcDateTime, PercentValue = null }]
        })
        {
            using var db = History(rows);
            var result = await IndexPricingInputs.ResolveAsync(db, new(), "NIFTY50", Cutoff, default);
            result.RiskFreeRate.Should().BeNull();
            result.DividendYield.Should().BeNull();
            result.PricingAsOf.Should().BeNull();
            result.PricingSource.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task PublicInputAgesUsePublicationDatesNotRefetchTimesAndExpireAtIstMidnight()
    {
        using var db = History(Bill with { ObservationDate = Day.AddDays(-14) }, Nifty with
        {
            ObservationDate = Day.AddDays(-7), PercentValue = 0,
            SourceUrl = Nifty.SourceUrl.Replace("14122026", "08122026")
        });
        var midnight = Cutoff.AddHours(13.5);
        var fresh = await IndexPricingInputs.ResolveAsync(db, new(), "NIFTY50", midnight.AddTicks(-1), default);
        fresh.DividendYield.Should().Be(0);
        var expired = await IndexPricingInputs.ResolveAsync(db, new(), "NIFTY50", midnight, default);
        expired.RiskFreeRate.Should().BeNull();
    }

    [Fact]
    public async Task DatedOverrideAllowsExplicitZeroButNotFuturePartialUndatedOrMismatchedPairs()
    {
        using var db = DbContextFactory.Create();
        var settings = new OptionsSettings
        {
            RiskFreeRate = 0, DividendYield = 0, PricingOverrideIndex = "NIFTY50", PricingOverrideAsOf = Day
        };
        var valid = await IndexPricingInputs.ResolveAsync(db, settings, "NIFTY50", Cutoff, default);
        valid.RiskFreeRate.Should().Be(0);
        valid.DividendYield.Should().Be(0);
        valid.PricingAsOf.Should().Be(Day);
        var wrong = await IndexPricingInputs.ResolveAsync(db, settings, "SENSEX", Cutoff, default);
        wrong.DividendYield.Should().BeNull();
        wrong.PricingSource.Should().Contain("unavailable");
        foreach (var date in new DateOnly?[] { null, Day.AddDays(1), Day.AddDays(-8), Day })
        {
            settings.PricingOverrideAsOf = date;
            if (date == Day) settings.DividendYield = null;
            var result = await IndexPricingInputs.ResolveAsync(db, settings, "NIFTY50", Cutoff, default);
            result.RiskFreeRate.Should().BeNull();
        }
    }
}
