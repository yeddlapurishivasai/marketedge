using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed class IndexAnalysisHistory(MarketEdgeDbContext db, TimeProvider clock)
{
    private const int Limit = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static void Validate(string index, string slot)
    {
        OptionsWorkspaceService.ValidateIndex(index);
        if (!AnalysisCalendar.IsSlot(slot))
            throw new ArgumentException("Choose W1, W2, M1, M2 or M3.");
    }

    private IQueryable<IndexAnalysisRun> History(string user, string index, string slot) =>
        db.IndexAnalysisRuns.Where(x => x.UserKey == user && x.IndexCode == index && x.Slot == slot
            && x.Status == "completed").OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id);

    private static PredictionOutput Parse(string? json) => json is not null
        && JsonSerializer.Deserialize<PredictionOutput>(json, Json) is { Source: "ai" } result
        ? result : throw new JsonException("Invalid analysis history.");

    public async Task<IReadOnlyList<PredictionOutput>> ListAsync(string user, string index, string slot, CancellationToken ct)
    {
        Validate(index, slot);
        var outputs = await History(user, index, slot).AsNoTracking().Take(Limit).Select(x => x.PredictionJson).ToListAsync(ct);
        return outputs.Select(Parse).ToList();
    }

    internal async Task<(IndexAnalysisRun? Claim, PredictionOutput? Replay)> ClaimAsync(
        string user, AnalysisRequest request, CancellationToken ct)
    {
        Validate(request.IndexCode, request.Slot);
        if (request.RequestId == Guid.Empty) throw new ArgumentException("A request ID is required.");
        var now = clock.GetUtcNow().UtcDateTime;
        var scope = db.IndexAnalysisRuns.Where(x => x.UserKey == user);
        var active = scope.Where(x => x.IndexCode == request.IndexCode && x.Slot == request.Slot && x.Status == "running");
        var prior = await scope.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
        if (prior != null)
        {
            if (prior.IndexCode != request.IndexCode || prior.Slot != request.Slot)
                throw new ArgumentException("Request ID already used with another index or horizon.");
            if (prior.Status != "completed")
                throw new ArgumentException("This request has already been submitted. Check history before starting another run.");
            return (null, Parse(prior.PredictionJson));
        }

        var pending = await active.SingleOrDefaultAsync(ct);
        if (pending != null)
        {
            if (pending.RequestedAt > now.AddMinutes(-4))
                throw new ArgumentException("An analysis is already running for this horizon.");
            await FailAsync(pending);
        }
        var claim = new IndexAnalysisRun { UserKey = user, RequestId = request.RequestId, IndexCode = request.IndexCode,
            Slot = request.Slot, RequestedAt = now };
        db.IndexAnalysisRuns.Add(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await active.AnyAsync(ct) || await scope.AnyAsync(x => x.RequestId == request.RequestId, ct))
                throw new ArgumentException("Analysis already submitted. Check history before retrying.");
            throw;
        }
        return (claim, null);
    }

    internal async Task FailAsync(IndexAnalysisRun claim)
    {
        claim.Status = "failed";
        claim.CompletedAt = clock.GetUtcNow().UtcDateTime;
        claim.PredictionJson = null;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    internal async Task CompleteAsync(IndexAnalysisRun claim, PredictionOutput output, CancellationToken ct)
    {
        if (output.Source != "ai" || output.Expiry == null || claim.Status != "running"
            || output.Slot != claim.Slot || output.IndexCode != claim.IndexCode)
            throw new InvalidOperationException("Invalid prediction history transition.");
        // The unique running claim remains locked until the output and retention changes commit.
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        claim.PredictionJson = JsonSerializer.Serialize(output, Json);
        claim.CompletedAt = clock.GetUtcNow().UtcDateTime;
        claim.Status = "completed";
        await db.SaveChangesAsync(ct);
        var older = await History(claim.UserKey, claim.IndexCode, claim.Slot).Skip(Limit).ToListAsync(ct);
        foreach (var row in older)
        {
            // Retain just request identity so an old retry cannot trigger another billed call.
            row.PredictionJson = null;
            row.Status = "pruned";
        }
        if (older.Count != 0) await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
    }
}
