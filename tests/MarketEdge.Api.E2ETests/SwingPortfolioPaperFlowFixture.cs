using System.Data;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

internal sealed class SwingPortfolioPaperFlowFixture
{
    internal static readonly DateOnly AsOf = new(2024, 1, 4);
    internal static readonly DateOnly Target = new(2024, 1, 5);
    internal static readonly DateTimeOffset Morning = Utc(Target, 4, 15);
    private static readonly DateTimeOffset Close = Utc(AsOf, 10, 0);
    private static readonly DateTimeOffset Finalized = Close.AddMinutes(10);
    private static readonly DateTimeOffset Cutoff = Utc(AsOf, 13, 30);
    private readonly string _connectionString;
    private readonly DbContextOptions<MarketEdgeDbContext> _options;
    private int _stage, _technical, _fundamental;

    public SwingPortfolioPaperFlowFixture(bool sharedMemoryOnly = false)
    {
        var database = Environment.GetEnvironmentVariable("MARKETEDGE_PORTFOLIO_TEST_DATABASE");
        if (database is null || !database.StartsWith("MarketEdge_PortfolioSmoke_", StringComparison.Ordinal)
            || !database.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException("Set MARKETEDGE_PORTFOLIO_TEST_DATABASE to a fresh local smoke database.");
        var server = sharedMemoryOnly ? "lpc:." : "localhost";
        _connectionString = $"Server={server};Database={database};Trusted_Connection=True;TrustServerCertificate=True;";
        _options = new DbContextOptionsBuilder<MarketEdgeDbContext>().UseSqlServer(_connectionString).Options;
    }

    public MutableClock Clock { get; } = new(Cutoff.AddMinutes(15));
    public MarketEdgeDbContext Open() => new(_options);

    public async Task SeedAsync(string firstTicker = "PAPERBUY", string secondTicker = "PAPERSKIP")
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using (var command = new SqlCommand("""
            SET NOCOUNT ON;
            DECLARE @Stage INT, @Technical INT, @Fundamental INT;
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('stage2_analysis', 'india', '2023-W52', 'completed', '2023-12-30T14:30:00', '2023-12-30T15:00:00');
            SET @Stage = SCOPE_IDENTITY();
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('scanner', 'india', '2024-W01', 'completed', '2024-01-04T10:40:00', '2024-01-04T10:50:00');
            SET @Technical = SCOPE_IDENTITY();
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            VALUES ('fundamentals', 'india', '2024-W01', 'completed', '2024-01-04T10:40:00', '2024-01-04T11:00:00');
            SET @Fundamental = SCOPE_IDENTITY();
            INSERT dbo.IndianTickers (Ticker, Exchange)
            VALUES (@FirstTicker, 'NSE'), (@SecondTicker, 'NSE'), ('PAPERNO', 'NSE');
            INSERT dbo.IndianStageAnalysisResults (RunId, WeekNumber, Symbol, CompanyName, SectorId, SectorName, IsStage2,
                Classification, Quadrant, ADClassification, ADRatio)
            SELECT @Stage, '2023-W52', Ticker, Ticker, 1, 'Synthetic sector', IIF(Ticker = 'PAPERNO', 0, 1),
                IIF(Ticker = @FirstTicker, 'continuing', 'reentry'), IIF(Ticker = @FirstTicker, 'leading', 'improving'),
                IIF(Ticker = @FirstTicker, 'accumulating', NULL), IIF(Ticker = @FirstTicker, 0.72, NULL)
            FROM dbo.IndianTickers WHERE Ticker IN (@FirstTicker, @SecondTicker, 'PAPERNO');
            ;WITH dates AS (
                SELECT TOP (205) CONVERT(DATE, DATEADD(day, -value, '2024-01-04')) AS d
                FROM GENERATE_SERIES(0, 310)
                WHERE DATEDIFF(day, '1900-01-01', DATEADD(day, -value, '2024-01-04')) % 7 BETWEEN 0 AND 4
                ORDER BY value)
            INSERT dbo.IndianBars1D (Ticker, BarDate, [Open], [High], [Low], [Close], Volume)
            SELECT v.t, d, 100, 103, IIF(d = '2024-01-01', 95, 98), 100, 1000
            FROM dates CROSS JOIN (VALUES (@FirstTicker), (@SecondTicker)) v(t);
            INSERT dbo.IndianTechnicalScannerResults (RunId, ScannerName, ScanDate, Symbol, CreatedAt)
            VALUES (@Technical, 'NSE_SETUP', '2024-01-04', @FirstTicker, '2024-01-04T10:45:00'),
                   (@Technical, 'NSE_SETUP', '2024-01-04', 'PAPERNO', '2024-01-04T10:45:00');
            INSERT dbo.IndianFundamentalIdeas
                (Ticker, EarningsDate, ConfidenceRationaleJson, CapturedAt, UpdatedAt, FundamentalConfidence)
            VALUES (@SecondTicker, '2024-01-03', '{"side":"long"}',
                '2024-01-04T10:45:00', '2024-01-04T10:45:00', 75);
            SELECT @Stage, @Technical, @Fundamental;
            """, connection))
        {
            command.Parameters.Add("@FirstTicker", SqlDbType.VarChar, 30).Value = firstTicker;
            command.Parameters.Add("@SecondTicker", SqlDbType.VarChar, 30).Value = secondTicker;
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException("Synthetic job IDs were not returned.");
            (_stage, _technical, _fundamental) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
        }

        await using var db = Open();
        var nextTen = Enumerable.Range(0, 16).Select(Target.AddDays)
            .Where(day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(10);
        db.AddRange(nextTen.Prepend(AsOf).Select(day => new PortfolioExchangeSession("india", day,
            Utc(day, 3, 45), Utc(day, 10, 0), "synthetic fixture", Utc(AsOf.AddDays(-1), 0, 0))));
        db.Add(new IndianRegimeSnapshot
        {
            AsOfDate = AsOf, ConditionAsOfDate = AsOf, BreadthAsOfDate = AsOf, Regime = "RiskOn",
            RegimeLabel = "Risk on", RegimeTone = "positive", Available = true,
            ConditionLabel = "Positive", ConditionTone = "positive", ConditionAvailable = true,
            BreadthLabel = "Positive", BreadthTone = "positive", BreadthAvailable = true,
            CreatedAt = Close.AddMinutes(65).UtcDateTime
        });
        await db.SaveChangesAsync();
    }

    public async Task<string> CertifyAsync()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        var digest = Output("@Digest", SqlDbType.VarChar, 64);
        var blocker = Output("@Blocker", SqlDbType.VarChar, 80);
        var summary = Output("@Summary", SqlDbType.NVarChar, -1);
        await using (var capture = Stored(connection, "dbo.SwingPortfolioContextCapture"))
        {
            capture.Parameters.AddRange([blocker, digest, summary, Output("@Payload", SqlDbType.NVarChar, -1)]);
            await capture.ExecuteNonQueryAsync();
        }
        if (blocker.Value is not DBNull)
            throw new InvalidOperationException($"Synthetic evidence was blocked: {blocker.Value}");
        using var snapshot = JsonDocument.Parse((string)summary.Value);
        var source = snapshot.RootElement;
        var universe = source.GetProperty("universeDigest").GetString();
        var proof = JsonSerializer.Serialize(new
        {
            version = "swing-certification/v1", calendarRef = "test/calendar", barFinalizerRef = "test/final-bars",
            stage2CoverageRef = "test/stage2", technicalCoverageRef = "test/technical", fundamentalCoverageRef = "test/fundamental",
            sourceDigest = (string)digest.Value,
            finalizedBarUniverseDigest = source.GetProperty("barUniverseDigest").GetString(),
            fundamentalUniverseDigest = universe,
            fundamentalHitCount = source.GetProperty("fundamentalHitCount").GetInt32(),
            fundamentalHitDigest = source.GetProperty("fundamentalHitDigest").GetString(),
            technicalScanners = source.GetProperty("scanners").EnumerateArray().Select(scanner => new
            {
                name = scanner.GetProperty("name").GetString(), hitCount = scanner.GetProperty("hitCount").GetInt32(),
                hitDigest = scanner.GetProperty("hitDigest").GetString(), completedUniverseDigest = universe
            }).ToArray()
        });
        await using var import = Stored(connection, "dbo.SwingPortfolioContextImport");
        import.Parameters.Add("@ProofJson", SqlDbType.NVarChar, -1).Value = proof;
        import.Parameters.Add("@Apply", SqlDbType.Bit).Value = true;
        await import.ExecuteNonQueryAsync();
        return (string)digest.Value;
    }

    private SqlCommand Stored(SqlConnection connection, string name)
    {
        var command = new SqlCommand(name, connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Market", SqlDbType.NVarChar, 10).Value = "india";
        command.Parameters.Add("@SessionDate", SqlDbType.Date).Value = AsOf;
        command.Parameters.Add("@ExchangeCloseUtc", SqlDbType.DateTime2).Value = Close.UtcDateTime;
        command.Parameters.Add("@BarsFinalizedUtc", SqlDbType.DateTime2).Value = Finalized.UtcDateTime;
        command.Parameters.Add("@CutoffUtc", SqlDbType.DateTime2).Value = Cutoff.UtcDateTime;
        command.Parameters.Add("@Stage2RunId", SqlDbType.Int).Value = _stage;
        command.Parameters.Add("@TechnicalRunId", SqlDbType.Int).Value = _technical;
        command.Parameters.Add("@FundamentalRunId", SqlDbType.Int).Value = _fundamental;
        return command;
    }

    private static SqlParameter Output(string name, SqlDbType type, int size) =>
        new(name, type, size) { Direction = ParameterDirection.Output };

    private static DateTimeOffset Utc(DateOnly day, int hour, int minute) =>
        new(day.ToDateTime(new(hour, minute), DateTimeKind.Utc));

    internal sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
