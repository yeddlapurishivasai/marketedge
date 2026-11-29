using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record ClawSessionDay(DateOnly Date, DateTimeOffset Open, DateTimeOffset Close);
public sealed record ClawSessionCalendar(Guid PortfolioId, string Market, IReadOnlyList<ClawSessionDay> Sessions);

public sealed partial class PortfolioService
{
    public async Task<ClawSessionCalendar> ReadPlanningCalendarAsync(PortfolioActor planner, Guid id, DateOnly from,
        DateOnly through, CancellationToken ct)
    {
        var portfolio = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == planner.TenantId, ct) ?? throw Missing();
        await AuthorizeAsync(portfolio, planner, "plan", ct);
        if (portfolio.Archived || portfolio.Strategy != "long_swing")
            throw Conflict("Only active Long Swing portfolios have a Swing schedule.");
        if (from == default || through < from || through.DayNumber - from.DayNumber > 61)
            throw Invalid("Supply an inclusive exchange-local date range of at most 62 days.");
        var now = clock.GetUtcNow();
        var sessions = await Calendar(portfolio)
            .Where(s => s.Date >= from && s.Date <= through && s.VerifiedAt <= now)
            .OrderBy(s => s.Date).Select(s => new ClawSessionDay(s.Date, s.Open, s.Close)).ToListAsync(ct);
        return new(id, portfolio.Market, sessions);
    }
}
