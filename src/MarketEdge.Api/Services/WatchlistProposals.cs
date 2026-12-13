using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private static SavedWatchPick[] ProposalPicks(WatchlistProposal proposal) =>
        JsonSerializer.Deserialize<SavedWatchPick[]>(proposal.PicksJson, PlanningJson)
            ?? throw new InvalidOperationException("Missing stored preview picks.");

    private static SavedWatchlistProposal SavedProposal(WatchlistProposal proposal) =>
        new(proposal.Id, proposal.PortfolioId, proposal.PlanId, proposal.TargetSession, proposal.LastAllowedSession,
            ProposalPicks(proposal).Select(p => p.Pick.Ticker!).ToArray());

    public Task<SavedWatchlistProposal> SaveWatchlistPreviewAsync(PortfolioActor actor, Guid id, PlanningFinalistSelectionRequest request,
        SwingPortfolioContextService source, CancellationToken ct) =>
        MutateAsync<SavedWatchlistProposal>(actor, id, "plan", async (row, now) =>
        {
            var finalists = ValidateFinalistTickers(request.Tickers);
            if (request.SnapshotId is not { Length: 64 } snapshot || request.Selection is not { Watchlist: { } picks } selection
                || selection.SnapshotId != snapshot || selection.PortfolioId != id || picks.Count > finalists.Count
                || picks.Any(p => p?.Ticker is not { } ticker || !finalists.Contains(ticker))
                || picks.Select(p => p.Ticker).Distinct(StringComparer.Ordinal).Count() != picks.Count)
                throw Invalid("Expected a single scoped finalist selection matching the preview snapshot.");
            var requestHash = Digest(JsonSerializer.Serialize(request, PlanningJson));
            var earlier = await db.Set<WatchlistProposal>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.PortfolioId == id && p.SnapshotId == snapshot, ct);
            if (earlier is not null)
            {
                if (earlier.PlannerId != actor.PrincipalId) throw Missing();
                if (earlier.RequestHash != requestHash) throw Conflict("A different selection was saved against this preview permit.");
                return SavedProposal(earlier); // A save retry must never rewrite a proposal or spend again.
            }
            var input = await PlanningInputAsync(row, source, now, ct, null, budgeted: true, caller: actor);
            var plan = await AcceptedPlanAsync(row, input, ct) ?? throw NoAcceptedPlanForPreview();
            if (input.Next.Date != selection.TargetSession || input.Shortlist.AvailableCount == 0)
                throw Conflict("Saving a proposal requires a funded preview for the current target.");
            await RequirePreviewPermitAsync(actor, row, input, plan, snapshot, now, ct);
            var candidates = ScopeFinalists(input.Shortlist.Candidates, request.Tickers!);
            var holdings = await PlanningHoldingsAsync(row, input.Previous, now, ct);
            var saved = picks.Select((pick, i) =>
            {
                var candidate = candidates[pick.Ticker!];
                var terms = ValidatePickThesis(pick, i + 1, holdings);
                return new SavedWatchPick(terms, ValidatePickTerms(terms, candidate), SetupKey(candidate));
            }).ToArray();
            await CheckPreviewFenceAsync(row, input, plan, ct);
            var proposal = new WatchlistProposal(Guid.NewGuid(), id, plan.Id, actor.PrincipalId, snapshot, requestHash,
                input.MaterialKey, row.Revision, input.Evidence.IsIntraday, input.Next.Date, input.LastSession,
                input.ValidUntil, now, JsonSerializer.Serialize(saved, PlanningJson));
            db.Add(proposal);
            Event(row, actor, "watchlist_preview_saved", $"Unpublished proposal {proposal.Id:D}: {saved.Length} picks for {input.Next.Date:yyyy-MM-dd}.", now);
            return SavedProposal(proposal);
        }, ct, interactiveWatchlist: true);

    public Task<WatchlistPromotionReceipt> ApproveWatchlistPreviewAsync(PortfolioActor actor, Guid id, Guid proposalId,
        ApproveWatchPicks request, SwingPortfolioContextService source, CancellationToken ct) =>
        MutateAsync<WatchlistPromotionReceipt>(actor, id, "plan", async (row, now) =>
        {
            var wanted = ValidateFinalistTickers(request.Tickers);
            if (wanted.Count == 0) throw Invalid("Select at least one saved pick.");
            var proposal = await db.Set<WatchlistProposal>().AsNoTracking().SingleOrDefaultAsync(p =>
                p.PortfolioId == id && p.Id == proposalId && p.PlannerId == actor.PrincipalId, ct) ?? throw Missing();
            var selected = ProposalPicks(proposal).Where(s => wanted.Contains(s.Pick.Ticker!)).ToArray();
            if (selected.Length != wanted.Count) throw Invalid("Approve only saved picks from this proposal.");
            if (now < proposal.SavedAt || now >= proposal.ValidUntil) throw Conflict("The saved proposal is no longer current.");
            var input = await PlanningInputAsync(row, source, now, ct, null, budgeted: true, caller: actor);
            var plan = await AcceptedPlanAsync(row, input, ct);
            if (plan is null || plan.Id != proposal.PlanId || input.Next.Date != proposal.TargetSession)
                throw Conflict("The accepted plan or target session has changed.");

            var subsetKey = Digest(string.Join("\n", selected.Select(s => s.Pick.Ticker)));
            var approvals = db.Set<WatchlistPromotion>().AsNoTracking().Where(p => p.PortfolioId == id && p.PlanId == plan.Id);
            var previous = await approvals.SingleOrDefaultAsync(p => p.ProposalId == proposalId && p.SubsetHash == subsetKey, ct);
            if (previous != null)
                return JsonSerializer.Deserialize<WatchlistPromotionReceipt>(previous.ReceiptJson, PlanningJson)
                    ?? throw new InvalidOperationException("Missing stored promotion receipt.");

            // Only independent additions against this same accepted plan may cross the original revision.
            // Settings, owner removals, fills and other mutations invalidate unapproved work.
            if (proposal.MaterialKey != input.MaterialKey || proposal.IsIntraday != input.Evidence.IsIntraday
                || proposal.LastAllowedSession != input.LastSession || row.Revision - proposal.BaseRevision !=
                    await approvals.CountAsync(p => p.Revision > proposal.BaseRevision && p.Revision <= row.Revision, ct))
                throw Conflict("Portfolio, calendar or evidence has changed since this proposal was saved.");

            var active = await db.Set<PortfolioWatchItem>().AsNoTracking().Where(i => i.PortfolioId == id && i.Status == "active"
                && i.FirstSession <= input.Next.Date && i.LastSession >= input.Next.Date)
                .OrderBy(i => i.Rank).ThenByDescending(i => i.PlanId == plan.Id).ThenBy(i => i.FirstSession)
                .ThenBy(i => i.Ticker).ToArrayAsync(ct);
            var waiting = active.ToDictionary(i => i.Ticker, StringComparer.Ordinal);
            var priorSelections = await db.Set<PortfolioPlanSelection>().AsNoTracking()
                .Where(s => s.PortfolioId == id && s.PlanId == plan.Id).Select(s => new { s.Ticker, s.Rank }).ToListAsync(ct);
            var existing = priorSelections.Select(s => s.Ticker).ToHashSet(StringComparer.Ordinal);
            var lastRank = Math.Max(priorSelections.Select(s => s.Rank).DefaultIfEmpty().Max(), active.Select(i => i.Rank).DefaultIfEmpty().Max());
            var additions = selected.Where(s => !waiting.ContainsKey(s.Pick.Ticker!)).ToArray();
            if (additions.Length > 0 && (active.Length + additions.Length > MaxWatchlist || lastRank > int.MaxValue - additions.Length))
                throw Conflict("The existing queue and proposed additions exceed watchlist capacity.");

            var current = CandidateSet(input.Evidence);
            var holdings = await PlanningHoldingsAsync(row, input.Previous, now, ct);
            var openCount = await SwingPositions(row).CountAsync(p => p.Status == "open", ct);
            var summary = await SummaryAsync(row, ct);
            var completed = await Calendar(row).Where(s => s.Close <= now && s.VerifiedAt <= now)
                .OrderByDescending(s => s.Date).Select(s => (DateOnly?)s.Date).FirstOrDefaultAsync(ct);
            var rank = lastRank;
            foreach (var s in selected)
            {
                var pick = s.Pick;
                var ticker = pick.Ticker!;
                if (!current.TryGetValue(ticker, out var candidate) || SetupKey(candidate) != s.SetupKey
                    || !candidate.ConfirmedSwingLows.TryGetValue(pick.StopEvidenceId!, out var stop) || s.Stop != stop
                    || completed is null || candidate.CompletedBarSession != completed || !(candidate.CompletedClose > stop))
                    throw Conflict($"{ticker}: setup, confirmed stop or latest completed close no longer supports this addition.");
                if (waiting.TryGetValue(ticker, out var retained))
                {
                    if (retained.SetupKey != s.SetupKey) throw Conflict($"{ticker}: a different setup is already waiting.");
                    continue; // Its terms and thesis remain the first accepted ones, not this proposal's terms.
                }
                if (existing.Contains(ticker) || !input.Shortlist.Candidates.ContainsKey(ticker))
                    throw Conflict($"{ticker}: already used, held, removed or blocked.");
                var allocationPct = PositionAllocationPct(pick.Confidence, "risk_on", row.MaxPositionAllocationPct);
                if (summary.Equity is not { } equity || EntryQuantity(summary.Cash, equity, pick.MaxEntry, stop,
                    pick.MaxQuantity, allocationPct) == 0
                    || (openCount >= SwingRotationPolicy.MaxOpenPositions && pick.Replacement is null))
                    throw Conflict($"{ticker}: no room for an entry at the saved ceiling under current cash, risk and position limits.");
                var nextRank = ++rank;
                if (pick.Replacement != null && (nextRank != 1 || !holdings.Any(h =>
                    h.Position.Id == pick.Replacement.PositionId && h.RotationReviewEligible)))
                    throw Conflict($"{ticker}: the saved rank-one replacement is not eligible at its append rank.");
            }

            await CheckPreviewFenceAsync(row, input, plan, ct);
            var added = additions.Select(s => s.Pick.Ticker!).ToArray();
            var retainedTickers = active.Select(i => i.Ticker).ToArray();
            // A duplicate covered by another proposal is a read, not another promotion or notification.
            var receiptId = new Guid(Convert.FromHexString(Digest($"watchlist-add/v1:{proposalId:D}:{subsetKey}"))[..16]);
            if (added.Length != 0) Bump(row);
            var result = new WatchlistPromotionReceipt(receiptId, proposalId, id, plan.Id, input.Next.Date, added,
                retainedTickers, retainedTickers.Concat(added).ToArray(), row.Revision);
            if (added.Length == 0) return result;
            db.Add(new WatchlistPromotion(receiptId, id, plan.Id, proposalId, subsetKey, row.Revision, clock.GetUtcNow(),
                JsonSerializer.Serialize(result, PlanningJson)));
            for (var i = 0; i < additions.Length; i++)
            {
                var s = additions[i];
                StageWatchPick(plan, s.Pick, lastRank + i + 1, s.Stop, s.SetupKey, proposal.LastAllowedSession);
                db.Add(new WatchlistPromotionItem(id, plan.Id, s.Pick.Ticker!, receiptId));
            }
            Event(row, actor, "watchlist_added", $"Receipt {receiptId:D}, proposal {proposalId:D}. Added {string.Join(", ", added)}; retained {active.Length}.", now);
            await EnqueueTelegramAddedAsync(row, receiptId, added, now, ct);
            return result;
        }, ct, interactiveWatchlist: true);
}
