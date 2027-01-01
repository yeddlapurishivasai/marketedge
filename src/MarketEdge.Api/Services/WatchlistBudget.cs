using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    public Task<WatchlistBudgetPermit> ReserveWatchlistBudgetAsync(PortfolioActor actor, Guid id, WatchlistBudgetRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession = null) =>
        MutateAsync<WatchlistBudgetPermit>(actor, id, "plan", async (row, now) =>
        {
            if (string.IsNullOrEmpty(request.SnapshotId) || request.SnapshotId.Length > 128)
                throw Invalid("A current screening snapshot is required.");
            if (await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == id && r.TargetSession == request.TargetSession, ct))
                throw Conflict("The model budget was already reserved for this portfolio and target session.");
            var input = await PlanningInputAsync(row, source, now, ct, scheduledSession, budgeted: true);
            if (await AcceptedPlanAsync(row, input, ct) is not null)
                throw Conflict("A plan has already been accepted. Do not start a paid call.");
            if (input.Shortlist.AvailableCount == 0) throw Conflict("An empty screen has no model budget to reserve.");
            if (request.TargetSession != input.Next.Date || request.SnapshotId != input.Snapshot(row.Revision, scheduledSession))
                throw Conflict("Screening context or accepted plan changed. Do not start a paid call.");
            const int limit = 150_000;
            db.Add(new WatchlistBudgetReservation(id, input.Next.Date, request.SnapshotId, actor.PrincipalId, now, limit));
            Event(row, actor, "watchlist_budget_reserved", $"Reserved at most USD 0.15 for {input.Next.Date:yyyy-MM-dd}; not a billing receipt.", now);
            return new(id, request.SnapshotId, input.Next.Date, true, limit);
        }, ct);
}
