using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private bool ExplicitRun(PortfolioActor actor, PaperPortfolio row) =>
        actor.WatchlistRunId is not null && actor.ScheduleJobId is null &&
        (actor.Worker is { Kind: "review" } worker
            ? worker.JobId == actor.WatchlistRunId && worker.PortfolioId == row.Id
            : AzureSwingBinding.For(config,row)?.ChatPlanner == actor.PrincipalId);

    public Task<WatchlistBudgetPermit> ReserveWatchlistBudgetAsync(PortfolioActor actor, Guid id, WatchlistBudgetRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession = null) =>
        ReservePlanningBudgetAsync(actor, id, request, source, ct, scheduledSession, preview: false);

    public Task<WatchlistBudgetPermit> ReservePreviewBudgetAsync(PortfolioActor actor, Guid id, WatchlistBudgetRequest request,
        SwingPortfolioContextService source, CancellationToken ct) =>
        ReservePlanningBudgetAsync(actor, id, request, source, ct, null, preview: true);

    private Task<WatchlistBudgetPermit> ReservePlanningBudgetAsync(PortfolioActor actor, Guid id, WatchlistBudgetRequest request,
        SwingPortfolioContextService source, CancellationToken ct, DateOnly? scheduledSession, bool preview) =>
        MutateAsync<WatchlistBudgetPermit>(actor, id, "plan", async (row, now) =>
        {
            if (string.IsNullOrEmpty(request.SnapshotId) || request.SnapshotId.Length > 128)
                throw Invalid("A current screening snapshot is required.");
            // Deliberately non-replayable: a lost response must never authorize a second paid attempt.
            if (!preview && !ExplicitRun(actor,row) && await db.Set<WatchlistBudgetReservation>().AnyAsync(r => r.PortfolioId == id && r.TargetSession == request.TargetSession, ct))
                throw Conflict("The model budget was already reserved for this portfolio and target session.");
            var input = await PlanningInputAsync(row, source, now, ct, scheduledSession, budgeted: true, caller: actor);
            var accepted = await AcceptedPlanAsync(row, input, ct);
            if (preview && accepted is null) throw NoAcceptedPlanForPreview();
            if (!preview && accepted is not null) throw Conflict("A plan has already been accepted. Do not start a paid call.");
            if (input.Shortlist.AvailableCount == 0) throw Conflict("An empty screen has no model budget to reserve.");
            var (snapshot, ticketId) = preview ? await PreviewOfferAsync(actor, row, input, accepted!, now, ct)
                : (input.Snapshot(row.Revision, scheduledSession), (Guid?)null);
            if (request.TargetSession != input.Next.Date || request.SnapshotId != snapshot)
                throw Conflict("Screening context or accepted plan changed. Do not start a paid call.");
            var limit = ticketId.HasValue ? PreviewTestMicroUsd : 150_000;
            if (ExplicitRun(actor,row))
            {
                var run = actor.WatchlistRunId!.Value;
                if (await db.Set<PortfolioActivity>().AnyAsync(a => a.Id == run, ct))
                    throw Conflict("This watchlist invocation was already admitted.");
                db.Add(new PortfolioActivity(run,id,actor.PrincipalId,"watchlist_run_started",snapshot,now));
            }
            else if (ticketId is { } ticket)
            {
                // MutateAsync holds the portfolio's update lock; admission, conditional consumption and audit commit together.
                var consumed = await PreviewTickets(id, input.Next.Date, accepted!.Id)
                    .Where(t => t.Id == ticket && t.ConsumedAt == null && t.IssuedAt <= now)
                    .ExecuteUpdateAsync(set => set.SetProperty(t => t.ConsumedAt, now)
                        .SetProperty(t => t.ConsumedBy, actor.PrincipalId).SetProperty(t => t.SnapshotId, snapshot), ct);
                if (consumed != 1) throw Conflict("The selected preview test ticket is no longer available.");
                Event(row, actor, "preview_test_ticket_consumed",
                    $"Ticket {ticket:D} for accepted plan {accepted.Id:D}, session {input.Next.Date:yyyy-MM-dd}; at most USD 0.20.", now);
            }
            else
            {
                db.Add(new WatchlistBudgetReservation(id, input.Next.Date, request.SnapshotId, actor.PrincipalId, now, limit));
                var detail = preview ? $" Preview of accepted plan {accepted!.Id:D}." : "";
                Event(row, actor, "watchlist_budget_reserved", $"Reserved at most USD 0.15 for {input.Next.Date:yyyy-MM-dd}; not a billing receipt.{detail}", now);
            }
            return new(id, request.SnapshotId, input.Next.Date, true, limit);
        }, ct, interactiveWatchlist: scheduledSession is null);
}
