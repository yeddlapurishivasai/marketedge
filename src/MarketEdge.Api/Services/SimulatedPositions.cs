using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    private const int MaxOpenAgentPositions = 100;

    public async Task<AgentPositionList> ReadPositionsAsync(PortfolioActor actor, Guid id, CancellationToken ct) =>
        await db.Set<PaperPortfolio>().AsNoTracking()
            .Where(p => p.Id == id && p.TenantId == actor.TenantId && !p.Archived
                && db.Set<PortfolioGrant>().Any(g => g.PortfolioId == p.Id && g.PrincipalId == actor.PrincipalId && g.CanReadPositions))
            .Select(p => new AgentPositionList(p.Id, p.Currency,
                db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == p.Id).Sum(x => x.Amount),
                db.Set<PortfolioPosition>().Where(x => x.PortfolioId == p.Id && x.Status == "open")
                    .OrderBy(x => x.Ticker).ThenBy(x => x.Id).ToList()))
            .SingleOrDefaultAsync(ct) ?? throw Missing();

    public Task<SimulatedPositionResult> OpenPositionAsync(PortfolioActor actor, Guid id,
        OpenSimulatedPositionRequest request, CancellationToken ct) =>
        MutateAsync(actor, id, "openPositions", async (row, now) =>
        {
            var symbol = request.Symbol;
            if (symbol is not { Length: > 0 and <= 80 } || string.IsNullOrWhiteSpace(symbol)
                || symbol.EnumerateRunes().Any(c => Rune.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                throw Invalid("Symbol must contain 1–80 printable characters.");
            symbol = symbol.Trim();
            if (request.InstrumentType is not ("stock" or "option" or "future") || request.Direction is not ("long" or "short")
                || request.Quantity is < 1 or > 1_000_000 || request.ContractMultiplier is < 1 or > 1_000_000
                || (request.InstrumentType == "stock" && request.ContractMultiplier != 1))
                throw Invalid("Invalid paper instrument, direction, quantity or contract multiplier.");
            ValidateSimulatedPrice(request.RequestId, request.Price, request.Source, opening: true);
            var cost = request.Price * request.Quantity * request.ContractMultiplier;
            if (!Money(cost)) throw Invalid("Entry notional exceeds the supported balance.");
            var hash = RequestHash(actor, "open", null, request.Price, request.ObservedAt, symbol,
                request.InstrumentType, request.Direction, request.Quantity, request.ContractMultiplier);
            if (await ReplayAsync(id, request.RequestId, hash, ct) is { } replay) return replay;
            ValidateFreshness(now, request.ObservedAt);
            if (cost > await CashAsync(row, ct)) throw Conflict("Insufficient cash to reserve full entry notional.");
            if (await Positions(row).CountAsync(x => x.Origin == "agent" && x.Status == "open", ct) >= MaxOpenAgentPositions)
                throw Conflict($"At most {MaxOpenAgentPositions} agent positions can be open at once.");
            var position = new PortfolioPosition
            {
                Id = Guid.NewGuid(), PortfolioId = id, Origin = "agent", Ticker = symbol, Direction = request.Direction!,
                InstrumentType = request.InstrumentType!, ContractMultiplier = request.ContractMultiplier, Quantity = request.Quantity,
                OpenedAt = now, Entry = request.Price, LastPrice = request.Price, EntryCost = cost,
                MarkAt = request.ObservedAt.ToUniversalTime(), Source = "simulated"
            };
            db.Add(position);
            return RecordSimulatedFill(row, actor, position, request.RequestId, hash, -cost, now);
        }, ct);

    public Task<SimulatedPositionResult> ClosePositionAsync(PortfolioActor actor, Guid id, Guid positionId,
        CloseSimulatedPositionRequest request, CancellationToken ct) =>
        CloseSimulatedAsync(actor, id, positionId, request, "closePositions", ct);

    public Task<SimulatedMarkResult> UpdatePositionAsync(PortfolioActor actor, Guid id, Guid positionId,
        CloseSimulatedPositionRequest request, CancellationToken ct) =>
        MutateAsync(actor, id, "updatePositions", async (row, now) =>
        {
            ValidateSimulatedPrice(request.RequestId, request.Price, request.Source, opening: false);
            var hash = RequestHash(actor, "update", positionId, request.Price, request.ObservedAt);
            var marks = db.Set<PortfolioPositionMark>();
            var previous = await marks.AsNoTracking().SingleOrDefaultAsync(m => m.PortfolioId == id && m.RequestId == request.RequestId, ct);
            if (previous is not null)
                return previous.RequestHash == hash ? previous.Receipt() : throw Conflict("Request ID was used for a different position mark.");
            // All writers hold the same portfolio update lock while checking the two receipt stores.
            if (await db.Set<PortfolioCashEntry>().AnyAsync(c => c.PortfolioId == id && c.RequestId == request.RequestId, ct))
                throw Conflict("Request ID was used for a cash event or fill.");
            ValidateFreshness(now, request.ObservedAt);
            var position = await Positions(row).SingleOrDefaultAsync(x => x.Id == positionId && x.Origin == "agent", ct) ?? throw Missing();
            if (position.Status != "open") throw Conflict("Position is not open.");
            if (request.Price == 0m && position.InstrumentType != "option")
                throw Invalid("Only an option can be marked at a simulated zero price.");
            if (request.ObservedAt < position.MarkAt || (request.ObservedAt == position.MarkAt && request.Price != position.LastPrice))
                throw Conflict("A mark cannot predate or contradict an observation already recorded at the same time.");
            var mark = new PortfolioPositionMark(id, request.RequestId, positionId, hash, request.Price, request.ObservedAt.ToUniversalTime());
            marks.Add(mark);
            position.LastPrice = mark.Price;
            position.MarkAt = mark.ObservedAt;
            position.Source = "simulated";
            Event(row, actor, "simulated_mark", FormattableString.Invariant($"{position.Id}: {position.Ticker} @ {mark.Price:0.######} (simulated)."), now);
            Bump(row);
            return mark.Receipt();
        }, ct);

    public Task<SimulatedPositionResult> OwnerCloseSimulatedAsync(PortfolioActor owner, Guid id, Guid positionId,
        CloseSimulatedPositionRequest request, CancellationToken ct) =>
        CloseSimulatedAsync(owner, id, positionId, request, null, ct);

    private Task<SimulatedPositionResult> CloseSimulatedAsync(PortfolioActor actor, Guid id, Guid positionId,
        CloseSimulatedPositionRequest request, string? capability, CancellationToken ct) =>
        MutateAsync(actor, id, capability, async (row, now) =>
        {
            ValidateSimulatedPrice(request.RequestId, request.Price, request.Source, opening: false);
            var hash = RequestHash(actor, capability is null ? "owner_close" : "agent_close", positionId, request.Price, request.ObservedAt);
            if (await ReplayAsync(id, request.RequestId, hash, ct) is { } replay) return replay;
            ValidateFreshness(now, request.ObservedAt);
            var position = await Positions(row).SingleOrDefaultAsync(x => x.Id == positionId && x.Origin == "agent", ct) ?? throw Missing();
            if (position.Status != "open") throw Conflict("Position is not open.");
            if (request.Price == 0m && position.InstrumentType != "option")
                throw Invalid("Only an option can be closed at a simulated zero price.");
            if (request.ObservedAt < position.MarkAt) throw Invalid("Close observation precedes the latest recorded observation.");
            var settlement = position.ValueAt(request.Price);
            position.LastPrice = request.Price;
            position.MarkAt = request.ObservedAt.ToUniversalTime();
            position.RealizedPnl = settlement - position.EntryCost;
            position.Status = "closed";
            position.ClosedAt = now;
            return RecordSimulatedFill(row, actor, position, request.RequestId, hash, settlement, now);
        }, ct);

    private SimulatedPositionResult RecordSimulatedFill(PaperPortfolio row, PortfolioActor actor, PortfolioPosition position,
        Guid requestId, string hash, decimal delta, DateTimeOffset now)
    {
        var opening = position.Status == "open";
        var side = opening == (position.Direction == "long") ? "buy" : "sell";
        var kind = opening ? "simulated_open" : "simulated_close";
        db.Add(new PortfolioFill(Guid.NewGuid(), row.Id, position.Id, requestId, side, position.Quantity,
            position.LastPrice!.Value, 0m, "simulated", position.MarkAt!.Value, now, hash));
        Ledger(row, requestId, kind, delta, position.Ticker, now);
        Event(row, actor, kind, FormattableString.Invariant(
            $"{position.Id}: {side} {position.Quantity} × {position.ContractMultiplier} {position.Ticker} @ {position.LastPrice:0.######} (simulated)."), now);
        Bump(row);
        return new(row.Id, position.Id, requestId, position.Status, delta, position.RealizedPnl);
    }

    // Both rows are immutable. Reconstruct the original receipt even after the position is closed or voided.
    private async Task<SimulatedPositionResult?> ReplayAsync(Guid id, Guid requestId, string hash, CancellationToken ct)
    {
        if (await HasMarkReceiptAsync(id, requestId, ct)) throw Conflict("Request ID was used for a position mark.");
        var ledger = await db.Set<PortfolioCashEntry>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.PortfolioId == id && x.RequestId == requestId, ct);
        if (ledger is null) return null;
        var original = await (from f in db.Set<PortfolioFill>().AsNoTracking()
                              join p in db.Set<PortfolioPosition>() on new { f.PortfolioId, Id = f.PositionId } equals new { p.PortfolioId, p.Id }
                              where f.PortfolioId == id && f.RequestId == requestId && f.RequestHash != null
                              select new { f.RequestHash, f.PositionId, p.EntryCost }).SingleOrDefaultAsync(ct);
        if (original?.RequestHash != hash) throw Conflict("Request ID was used for a different operation or payload.");
        var opening = ledger.Kind == "simulated_open";
        return new(id, original.PositionId, requestId, opening ? "open" : "closed", ledger.Amount,
            opening ? null : ledger.Amount - original.EntryCost);
    }

    private Task<bool> HasMarkReceiptAsync(Guid id, Guid requestId, CancellationToken ct) =>
        db.Set<PortfolioPositionMark>().AnyAsync(m => m.PortfolioId == id && m.RequestId == requestId, ct);

    private static string RequestHash(PortfolioActor actor, string operation, Guid? positionId, decimal price,
        DateTimeOffset observedAt, string? symbol = null, string? instrument = null, string? direction = null,
        int? quantity = null, int? multiplier = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor.PrincipalId, operation, positionId, price = price.ToString("0.######", CultureInfo.InvariantCulture),
            observedAt.UtcTicks, source = "simulated", symbol, instrument, direction, quantity, multiplier
        })));

    private static void ValidateSimulatedPrice(Guid id, decimal price, string? source, bool opening)
    {
        if (id == Guid.Empty || source != "simulated" || price is < 0m or > 1_000_000_000m || (opening && price == 0m)
            || decimal.Round(price, 6) != price)
            throw Invalid("Supply a request ID, source 'simulated' and a paper price up to 1 billion with at most six decimals. Only option marks and closes permit zero.");
    }

    private static void ValidateFreshness(DateTimeOffset now, DateTimeOffset observedAt)
    {
        if (observedAt > now || observedAt < now.AddMinutes(-15))
            throw Invalid("Paper observation must be from the last 15 minutes and not in the future.");
    }
}
