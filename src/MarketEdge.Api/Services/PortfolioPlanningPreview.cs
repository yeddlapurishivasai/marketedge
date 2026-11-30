using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    // This ticket type is one strictly bounded $0.20 attempt, not a balance or caller-supplied amount.
    private const int PreviewTestMicroUsd = 200_000;

    private static PortfolioError NoAcceptedPlanForPreview() =>
        Conflict("Preview requires a currently accepted plan for the target session.");

    private static string PreviewSnapshot(PaperPortfolio row, PlanningInput input, PortfolioPlan accepted) =>
        Digest($"force-preview/v1:{accepted.Id:D}:{input.Snapshot(row.Revision, null)}");

    private static string TicketSnapshot(PortfolioActor actor, string baseSnapshot, Guid ticketId) =>
        Digest($"force-preview/test-ticket-200k/v1:{baseSnapshot}:{ticketId:D}:{actor.PrincipalId:D}");

    private IQueryable<WatchlistPreviewTestTicket> PreviewTickets(Guid portfolioId, DateOnly target, Guid acceptedPlanId) =>
        db.Set<WatchlistPreviewTestTicket>().Where(t => t.PortfolioId == portfolioId && t.TargetSession == target
            && t.AcceptedPlanId == acceptedPlanId);

    private async Task<(string Snapshot, Guid? TicketId)> PreviewOfferAsync(PortfolioActor actor, PaperPortfolio row,
        PlanningInput input, PortfolioPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        var baseSnapshot = PreviewSnapshot(row, input, plan);
        if (ExplicitRun(actor,row)) return (Digest($"owner-update:{baseSnapshot}:{actor.WatchlistRunId:D}"), null);
        if (!await db.Set<WatchlistBudgetReservation>().AsNoTracking()
            .AnyAsync(r => r.PortfolioId == row.Id && r.TargetSession == input.Next.Date, ct))
            return (baseSnapshot, null);
        var ticket = await PreviewTickets(row.Id, input.Next.Date, plan.Id).AsNoTracking()
            .Where(t => t.ConsumedAt == null && t.IssuedAt <= now).OrderBy(t => t.Slot)
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
        if (ticket is null) throw Conflict("Preview unavailable: session budget already reserved and no unused test ticket for this accepted plan.");
        return (TicketSnapshot(actor, baseSnapshot, ticket.Value), ticket);
    }

    public async Task<object> PreviewScreenAsync(PortfolioActor actor, Guid id, SwingPortfolioContextService source, CancellationToken ct)
    {
        var (row, input, now) = await ReadScreenInputAsync(actor, id, source, null, ct, interactiveWatchlist: true);
        var plan = await AcceptedPlanAsync(row, input, ct) ?? throw NoAcceptedPlanForPreview();
        var offer = await PreviewOfferAsync(actor, row, input, plan, now, ct);
        var result = await EligibleScreenAsync(row, input, offer.Snapshot, plan.Id, ct);
        await CheckPreviewFenceAsync(row, input, plan, ct);
        return offer.TicketId.HasValue ? result with { TestMaxMicroUsd = PreviewTestMicroUsd } : result;
    }

    public async Task<object> PreviewFinalistsAsync(PortfolioActor actor, Guid id, PlanningFinalistsRequest request,
        SwingPortfolioContextService source, CancellationToken ct)
    {
        var (row, input, now) = await ReadScreenInputAsync(actor, id, source, null, ct, interactiveWatchlist: true);
        var plan = await AcceptedPlanAsync(row, input, ct) ?? throw NoAcceptedPlanForPreview();
        if (request.SnapshotId is not { Length: 64 } snapshot) throw Conflict("A current preview snapshot is required.");
        var result = await FinalistContextAsync(actor, row, input, now, snapshot,
            request.Tickers ?? throw Invalid("Expected 0-10 finalists."), ct, previewOf: plan);
        await CheckPreviewFenceAsync(row, input, plan, ct);
        return result;
    }

    private async Task RequirePreviewPermitAsync(PortfolioActor actor, PaperPortfolio row, PlanningInput input,
        PortfolioPlan plan, string snapshot, DateTimeOffset now, CancellationToken ct)
    {
        if (input.Shortlist.AvailableCount == 0)
        {
            if ((await PreviewOfferAsync(actor, row, input, plan, now, ct)).Snapshot != snapshot)
                throw Conflict("Empty preview snapshot changed.");
            return; // No finalists or raw evidence, so no reservation or ticket is needed.
        }
        var baseSnapshot = PreviewSnapshot(row, input, plan);
        if (ExplicitRun(actor,row))
        {
            if (snapshot != Digest($"owner-update:{baseSnapshot}:{actor.WatchlistRunId:D}"))
                throw Conflict("The watchlist changed during this run.");
            await RequireScreenReservationAsync(actor,row,input,snapshot,ct);
            return;
        }
        if (snapshot == baseSnapshot)
        {
            await RequireScreenReservationAsync(actor, row, input, snapshot, ct);
            return;
        }
        // The next offer may already be slot two (or exhausted). A chart read must use its *own* consumed ticket.
        var ticket = await PreviewTickets(row.Id, input.Next.Date, plan.Id).AsNoTracking()
            .Where(t => t.ConsumedAt <= now && t.ConsumedBy == actor.PrincipalId && t.SnapshotId == snapshot)
            .Select(t => (Guid?)t.Id).SingleOrDefaultAsync(ct);
        if (ticket is null || TicketSnapshot(actor, baseSnapshot, ticket.Value) != snapshot)
            throw Conflict("No matching consumed preview permit for the current plan, revision and evidence.");
    }

    private async Task CheckPreviewFenceAsync(PaperPortfolio row, PlanningInput input, PortfolioPlan accepted, CancellationToken ct)
    {
        // A read spans several queries. Do not release evidence assembled across a concurrent plan or portfolio change.
        var now = clock.GetUtcNow();
        if (now >= input.ValidUntil || (now < input.Previous.Close) != input.Evidence.IsIntraday
            || !await db.Set<PaperPortfolio>().AsNoTracking().AnyAsync(p => p.Id == row.Id && p.Revision == row.Revision
                && db.Set<PortfolioPlan>().Any(plan => plan.PortfolioId == p.Id && plan.Id == accepted.Id && plan.Active), ct))
            throw Conflict("Preview session, portfolio revision, or accepted plan changed.");
    }
}
