using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Security.Claims;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MarketEdge.Portfolios.Worker")]

namespace MarketEdge.Portfolios.Worker.Execution;

[Table("ScalpSelections", Schema = "portfolio"), PrimaryKey(nameof(TenantId), nameof(OwnerId), nameof(PortfolioId))]
internal sealed class LiveSelection
{
    public Guid TenantId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid PortfolioId { get; init; }
    public Guid AccountId { get; set; }
    public int Lots { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; }
}

[Table("ScalpDecisions", Schema = "portfolio")]
internal sealed record LiveDecision(Guid Id, Guid RunId, int Sequence, DateTimeOffset SignalAt,
    DateTimeOffset EntryAt, DateOnly Expiry, decimal Strike, string Right, int LotSize, decimal NiftyStop);

internal readonly record struct IndiaDay(Guid TenantId, Guid OwnerId, Guid PortfolioId, DateOnly SessionDate)
{
    internal static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    internal static DateOnly Date(DateTimeOffset at) => DateOnly.FromDateTime(at.ToOffset(Ist).DateTime);
}

internal sealed record ApprovalTerms(Guid SessionVersion, int Lots, int MaxEntries, decimal MaxDebit,
    decimal MaxDailyLoss, string PolicyVersion, DateTimeOffset ExpiresAt);

[Table("ScalpAuthorizations", Schema = "portfolio")]
internal sealed class Authorization
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid PortfolioId { get; init; }
    public DateOnly SessionDate { get; init; }
    public Guid AccountId { get; init; }
    public required string Broker { get; init; }
    public required string BrokerUserId { get; init; }
    public Guid SessionVersion { get; init; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
    public int Lots { get; init; }
    public int MaxEntries { get; init; }
    public decimal MaxDebit { get; init; }
    public decimal MaxDailyLoss { get; init; }
    public required string PolicyVersion { get; init; }
    public DateTimeOffset ApprovedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? SelectionVersion { get; init; }
    public decimal? StopPercent { get; init; }
    public decimal? TargetPercent { get; init; }
    public decimal? LimitOffset { get; init; }
    internal IndiaDay Day => new(TenantId, OwnerId, PortfolioId, SessionDate);
}

[Table("ScalpIntents", Schema = "portfolio")]
internal sealed class ExecutionIntent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid AuthorizationId { get; init; }
    public Guid AuthorizationVersion { get; init; }
    public required string Broker { get; init; }
    public required string BrokerUserId { get; init; }
    public Guid SignalId { get; init; }
    public DateTimeOffset SignalAt { get; init; }
    public required string Symbol { get; init; }
    public required string InstrumentId { get; init; }
    public DateOnly Expiry { get; init; }
    public decimal Strike { get; init; }
    public required string Right { get; init; }
    public int LotSize { get; init; }
    public decimal TickSize { get; init; }
    public int Units { get; init; }
    public bool Active { get; set; } = true;
    public string State { get; set; } = "Reserved";
    public DateTimeOffset UpdatedAt { get; set; }
    [ConcurrencyCheck] public int Revision { get; set; }
    public decimal? GrossInr { get; set; }
    public List<ExecutionOrder> Orders { get; } = [];
    public Protection? Protection { get; set; }
}

[Table("ScalpOrders", Schema = "portfolio")]
internal sealed class ExecutionOrder
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)] public Guid Id { get; init; } = Guid.NewGuid();
    public Guid IntentId { get; init; }
    public required string Leg { get; init; }
    public string? BrokerOrderId { get; set; }
    public int Units { get; set; }
    public decimal LimitPrice { get; set; }
    public int Filled { get; set; }
    [Precision(19, 8)] public decimal? AveragePrice { get; set; }
    public string Status { get; set; } = "Submitting";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CancelRequestedAt { get; set; }
    public List<ExecutionFill> Fills { get; } = [];
    internal string Tag => Id.ToString("N")[..20];
}

[Table("ScalpOrderFills", Schema = "portfolio")]
internal sealed record ExecutionFill(Guid OrderId, string TradeId, int Units, decimal Price, DateTimeOffset FilledAt);

[Table("ScalpProtection", Schema = "portfolio")]
internal sealed class Protection
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)] public Guid IntentId { get; init; }
    public long? TriggerId { get; set; }
    public int Units { get; set; }
    public decimal LastPrice { get; set; }
    public decimal StopTrigger { get; set; }
    public decimal StopLimit { get; set; }
    public decimal? TargetTrigger { get; set; }
    public decimal? TargetLimit { get; set; }
    public string Status { get; set; } = "Submitting";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CancelRequestedAt { get; set; }
}

// Shared mapping of the DACPAC ledger. Session checks select identity
// metadata only: the market-data token is neither loaded nor an order credential.
internal sealed class ExecutionLedger(DbContextOptions<ExecutionLedger> options) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder b) =>
        b.Properties<decimal>().HavePrecision(19, 4);

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PaperPortfolio>().ToTable("Portfolios", "portfolio");
        b.Entity<BrokerAccount>().ToTable("BrokerAccounts", "dbo");
        b.Entity<PortfolioExchangeSession>().ToTable("ExchangeSessions", "portfolio").Ignore(x => x.CandleClose)
            .HasKey(x => new { x.Market, x.Date });
        b.Entity<MarketEdgeUser>().ToTable("MarketEdgeUsers", "dbo");
        b.Entity<ScalpRun>();
        b.Entity<PortfolioAutomation>().ToTable("Automation", "portfolio");
        MapOrders(b);
    }

    internal static void MapOrders(ModelBuilder b)
    {
        b.Entity<Authorization>();
        b.Entity<LiveSelection>();
        b.Entity<LiveDecision>();
        b.Entity<ExecutionIntent>().HasMany(x => x.Orders).WithOne().HasForeignKey(x => x.IntentId);
        b.Entity<ExecutionIntent>().HasOne(x => x.Protection).WithOne().HasForeignKey<Protection>(x => x.IntentId);
        b.Entity<ExecutionOrder>().HasMany(x => x.Fills).WithOne().HasForeignKey(x => x.OrderId);
        b.Entity<ExecutionFill>().HasKey(x => new { x.OrderId, x.TradeId });
    }

    internal IQueryable<Authorization> Approved(IndiaDay day) => Set<Authorization>().Where(a =>
        a.TenantId == day.TenantId && a.OwnerId == day.OwnerId &&
        a.PortfolioId == day.PortfolioId && a.SessionDate == day.SessionDate);

    internal Task<bool> EligibleAsync(IndiaDay day, bool entry, CancellationToken ct) =>
        Set<PaperPortfolio>().AnyAsync(p => p.Id == day.PortfolioId && p.TenantId == day.TenantId &&
            p.OwnerId != Guid.Empty && p.Market == "india" && p.Strategy == "intraday_options_scalping" &&
            (!entry || !p.Archived), ct);

    internal Task<bool> InSessionAsync(IndiaDay day, DateTimeOffset now, DateTimeOffset expires, CancellationToken ct) =>
        Set<PortfolioExchangeSession>().AnyAsync(s => s.Market == "india" && s.Date == day.SessionDate &&
            s.VerifiedAt <= now && s.Open <= now && now < s.Close && expires <= s.Close, ct);

    internal Task<BrokerRoute?> ConnectedAsync(IndiaDay day, Guid accountId, DateTimeOffset now, CancellationToken ct) =>
        Set<BrokerAccount>().Where(a => a.Id == accountId && a.TenantId == day.TenantId && a.OwnerId == day.OwnerId &&
            a.Market == "india" && (a.Broker == "zerodha" || a.Broker == "sahi") &&
            a.Status == "connected" && a.BrokerUserId != null && a.ProtectedToken != null &&
            a.LoginAt <= now && a.ExpiresAt > now)
        .Select(a => new BrokerRoute(day, accountId, a.Broker, a.BrokerUserId!, a.Version, a.ExpiresAt!.Value))
        .SingleOrDefaultAsync(ct);
}

internal sealed record BrokerRoute(IndiaDay Day, Guid AccountId, string Broker, string UserId,
    Guid SessionVersion, DateTimeOffset ExpiresAt);

// Revocation never requires a connected broker session.
internal sealed class IndiaAuthorizations(ExecutionLedger db, AuthOptions auth, TimeProvider clock)
{
    private IndiaDay Owner(ClaimsPrincipal caller, Guid portfolioId, DateOnly date)
    {
        if (!auth.Enabled || caller.Identity?.IsAuthenticated != true ||
            !PortfolioIdentity.HasScope(caller, "access_as_user") || caller.HasClaim("idtyp", "app"))
            throw new PortfolioError(403, "Delegated sign-in required.");
        var actor = PortfolioIdentity.Actor(caller);
        return new(actor.TenantId, actor.PrincipalId, portfolioId, date);
    }

    public async Task<Guid> ApproveAsync(ClaimsPrincipal caller, Guid portfolioId, DateOnly date,
        Guid accountId, ApprovalTerms terms, CancellationToken ct, LiveSelection? selection = null,
        decimal? stopPercent = null, decimal? limitOffset = null, decimal? targetPercent = null)
    {
        var day = Owner(caller, portfolioId, date);
        var now = clock.GetUtcNow();
        if (IndiaDay.Date(now) != date || terms.ExpiresAt <= now || terms.Lots <= 0 || terms.MaxEntries <= 0 ||
            terms.MaxDebit <= 0 || terms.MaxDailyLoss <= 0 || terms.SessionVersion == Guid.Empty ||
            string.IsNullOrWhiteSpace(terms.PolicyVersion) || terms.PolicyVersion.Length > 80 ||
            !await db.EligibleAsync(day, true, ct) || !await db.InSessionAsync(day, now, terms.ExpiresAt, ct))
            throw new PortfolioError(409, "Invalid India execution day or terms.");
        var route = await db.ConnectedAsync(day, accountId, now, ct);
        if (route is null || string.IsNullOrWhiteSpace(route.UserId) || route.SessionVersion != terms.SessionVersion ||
            terms.ExpiresAt > route.ExpiresAt || await db.Approved(day).AnyAsync(a => a.AccountId == accountId, ct))
            throw new PortfolioError(409, "Account unavailable or already authorized.");
        var approval = new Authorization
        {
            TenantId = day.TenantId, OwnerId = day.OwnerId, SessionDate = date, PortfolioId = portfolioId,
            AccountId = accountId, Broker = route.Broker, BrokerUserId = route.UserId,
            SessionVersion = route.SessionVersion, Lots = terms.Lots, MaxEntries = terms.MaxEntries,
            MaxDebit = terms.MaxDebit, MaxDailyLoss = terms.MaxDailyLoss, PolicyVersion = terms.PolicyVersion,
            ApprovedAt = now, ExpiresAt = terms.ExpiresAt, SelectionVersion = selection?.Version,
            StopPercent = stopPercent, LimitOffset = limitOffset, TargetPercent = targetPercent
        };
        db.Add(approval);
        await db.SaveChangesAsync(ct);
        return approval.Version;
    }

    public async Task RevokeAsync(ClaimsPrincipal caller, Guid portfolioId, DateOnly date,
        Guid accountId, Guid version, CancellationToken ct)
    {
        var day = Owner(caller, portfolioId, date);
        var approval = await db.Approved(day).SingleOrDefaultAsync(a =>
            a.AccountId == accountId && a.Version == version && a.RevokedAt == null, ct)
            ?? throw new PortfolioError(404, "Authorization not found.");
        approval.RevokedAt = clock.GetUtcNow();
        approval.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }
}
