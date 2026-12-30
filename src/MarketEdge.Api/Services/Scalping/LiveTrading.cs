using MarketEdge.Api.Authentication;
using MarketEdge.Api.Models;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services.Scalping;

public sealed class LiveTrading
{
    public bool Enabled { get; set; }
    public bool ZerodhaVerified { get; set; }
    public bool SahiVerified { get; set; }
    public Guid SahiAccountId { get; set; }
    public decimal SahiTargetPercent { get; set; }
    public bool RegisteredEgress { get; set; }
    public string? PolicyVersion { get; set; }
    public int MaxLots { get; set; }
    public int MaxUnits { get; set; }
    public int MaxEntries { get; set; }
    public decimal MaxDebit { get; set; }
    public decimal MaxDailyLoss { get; set; }
    public decimal StopPercent { get; set; }
    public decimal LimitOffset { get; set; }
    public decimal EmergencyDiscountPercent { get; set; }

    public bool Verified(string broker, Guid accountId) => broker switch
    {
        "zerodha" => ZerodhaVerified,
        "sahi" => SahiVerified && SahiAccountId != Guid.Empty && SahiAccountId == accountId,
        _ => false
    };

    public string? Blocker(string broker, Guid accountId)
    {
        if (!Enabled || !Verified(broker, accountId)) return "Live trading is disabled for this account.";
        if (!RegisteredEgress) return "Broker egress registration is required.";
        if (broker == "sahi" && (SahiTargetPercent <= 0 || SahiTargetPercent >= 1_000_000_000_000_000m ||
            decimal.Round(SahiTargetPercent, 4) != SahiTargetPercent)) return "Configure a positive Sahi premium target percentage.";
        if (string.IsNullOrWhiteSpace(PolicyVersion) || PolicyVersion.Length > 80 || MaxLots <= 0 ||
            MaxUnits <= 0 || MaxEntries is < 1 or > 5 || MaxDebit <= 0 || MaxDailyLoss <= 0 ||
            StopPercent is <= 0 or >= 100 || LimitOffset <= 0 || EmergencyDiscountPercent is <= 0 or >= 100 ||
            new[] { StopPercent, LimitOffset, MaxDebit, MaxDailyLoss }.Any(x => decimal.Round(x, 4) != x))
            return "Deployment risk limits or stop policy are incomplete.";
        return null;
    }

    internal bool Matches(Authorization a) => Blocker(a.Broker, a.AccountId) == null && a.SelectionVersion.HasValue &&
        (a.Broker != "sahi" || a.TargetPercent == SahiTargetPercent) &&
        a.PolicyVersion == PolicyVersion && a.StopPercent == StopPercent && a.LimitOffset == LimitOffset &&
        a.Lots <= MaxLots && a.MaxDebit == MaxDebit && a.MaxDailyLoss == MaxDailyLoss && a.MaxEntries == MaxEntries;

    internal static async Task<bool> MemberAsync(ExecutionLedger db, MarketEdgeAccess access, Guid tenant,
        Guid id, bool admin, CancellationToken ct) =>
        access.Configured && tenant == access.TenantId && (id == access.RootAdminObjectId ||
        await db.Set<MarketEdgeUser>().AnyAsync(u => u.TenantId == tenant && u.ObjectId == id && u.Enabled &&
            (u.Role == "Admin" || !admin && u.Role == "User"), ct));

    internal static async Task<bool> RunningAsync(ExecutionLedger db, MarketEdgeAccess access, IndiaDay day,
        DateTimeOffset now, CancellationToken ct, Guid? signalId = null)
    {
        var engine = await (from p in db.Set<PaperPortfolio>()
                            join r in db.Set<ScalpRun>() on p.Id equals r.PortfolioId
                            join a in db.Set<PortfolioAutomation>() on p.Id equals a.PortfolioId
                            where p.TenantId == day.TenantId && p.Id == day.PortfolioId && !p.Archived &&
                                p.Market == "india" && p.Strategy == ScalpSession.Strategy && !r.Simulation &&
                                r.Session == day.SessionDate && r.Active && r.Status == "running" && r.LeaseUntil > now &&
                                a.TenantId == p.TenantId && a.Session == r.Session && a.StartedAt != null &&
                                (!signalId.HasValue || r.OpenTrade && db.Set<LiveDecision>().Any(d =>
                                    d.RunId == r.Id && d.Id == signalId && d.EntryAt >= now.AddSeconds(-3) &&
                                    d.EntryAt <= now && d.SignalAt >= a.StartedAt))
                            select new { p.OwnerId }).SingleOrDefaultAsync(ct);
        return engine != null && await MemberAsync(db, access, day.TenantId, engine.OwnerId, true, ct) &&
            await MemberAsync(db, access, day.TenantId, day.OwnerId, false, ct);
    }
}
