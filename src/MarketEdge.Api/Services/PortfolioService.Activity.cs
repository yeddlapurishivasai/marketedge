using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed record PortfolioActivityPage(string TimeZone, IReadOnlyList<PortfolioActivityDay> Days, DateOnly? NextBefore);
public sealed record PortfolioActivityDay(DateOnly Date, IReadOnlyList<PortfolioTradeRow> Trades,
    IReadOnlyList<PortfolioActivityDetail> Details);
public sealed record PortfolioTradeRow(string Id, DateTimeOffset At, string Kind, string? Ticker, int? Quantity,
    decimal? Price, decimal? Fee, decimal? PreviousStop, decimal? Stop, decimal? RealizedPnl, string? Reason,
    string? ReplacementReason = null);
public sealed record PortfolioActivityDetail(string Id, DateTimeOffset At, string Kind, string? Detail, decimal? Amount = null);

public sealed partial class PortfolioService
{
    private sealed record ActivityReceipt(SwingRunAction?[]? Actions);
    private static readonly JsonSerializerOptions ReceiptOptions = new(JsonSerializerDefaults.Web);

    public async Task<PortfolioActivityPage> ReadActivityAsync(PortfolioActor owner, Guid id, DateOnly? before,
        int days, CancellationToken ct)
    {
        var book = await Readable(owner).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Missing();
        if (days is < 1 or > 7 || before == DateOnly.MinValue)
            throw Invalid("Request 1–7 exchange days and a valid exclusive date.");

        var zone = TimeZoneInfo.FindSystemTimeZoneById(book.Market == "india" ? "Asia/Kolkata" : "America/New_York");
        DateTimeOffset Midnight(DateOnly date) => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), zone);
        DateTimeOffset Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone);

        var ticks = db.Set<PortfolioTick>().AsNoTracking().Where(x => x.PortfolioId == id);
        var fills = db.Set<PortfolioFill>().AsNoTracking().Where(x => x.PortfolioId == id);
        var activity = db.Set<PortfolioActivity>().AsNoTracking().Where(x => x.PortfolioId == id);
        var cash = db.Set<PortfolioCashEntry>().AsNoTracking().Where(x => x.PortfolioId == id);
        var times = ticks.Select(x => x.At).Concat(fills.Select(x => x.At))
            .Concat(activity.Select(x => x.At)).Concat(cash.Select(x => x.At));

        // Seek past whole local days (including 23/25-hour days) without reading old receipts or splitting a day.
        var end = before is { } cursor ? Midnight(cursor) : DateTimeOffset.MaxValue;
        var start = end;
        var dates = new List<DateOnly>();
        while (dates.Count < days)
        {
            var last = await times.Where(t => t < start).MaxAsync(t => (DateTimeOffset?)t, ct);
            if (last is null) break;
            var date = DateOnly.FromDateTime(Local(last.Value).DateTime);
            dates.Add(date);
            start = Midnight(date);
        }
        if (dates.Count == 0) return new(zone.Id, [], null);
        var more = dates.Count == days && await times.AnyAsync(t => t < start, ct);

        var runs = (await ticks.Where(x => x.At >= start && x.At < end)
            .OrderBy(x => x.At).ThenBy(x => x.RequestId).ToListAsync(ct))
            .Select(t => (Tick: t, Actions: ReadActions(t.ResultJson))).ToArray();
        var pageFills = await fills.Where(x => x.At >= start && x.At < end)
            .OrderBy(x => x.At).ThenBy(x => x.Id).ToListAsync(ct);
        var ids = pageFills.Select(x => x.PositionId)
            .Concat(runs.SelectMany(r => r.Actions ?? []).Select(a => a?.PositionId).OfType<Guid>()).Distinct().ToArray();
        Dictionary<Guid, PortfolioPosition> positions = ids.Length == 0 ? [] :
            await Positions(book).AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        var trades = new List<PortfolioTradeRow>();
        var details = new List<PortfolioActivityDetail>();

        // Fills are authoritative. Consume each once, in receipt order, even when several positions share a ticker.
        var unmatched = pageFills.ToDictionary(f =>
            (f.RequestId, f.PositionId, Kind: FillKind(f, positions.GetValueOrDefault(f.PositionId))));
        foreach (var (tick, actions) in runs)
        {
            var at = Local(tick.At);
            if (actions is null)
            {
                details.Add(new($"tick:{tick.RequestId}", at, "check", "Check details unavailable."));
                continue;
            }
            for (var i = 0; i < actions.Length; i++)
            {
                var action = actions[i];
                if (action is null or { Kind: "skip", Reason: "hold" }) continue;
                var key = $"tick:{tick.RequestId}:{i}";
                var position = action.PositionId is { } pid ? positions.GetValueOrDefault(pid) : null;
                if (action.Kind is "entry" or "exit")
                {
                    if (action.PositionId is { } positionId && unmatched.Remove((tick.RequestId, positionId, action.Kind), out var fill))
                        trades.Add(FillRow(fill, position, at, action));
                    else
                        details.Add(new(key, at, "unmatched_action", $"{action.Ticker} {action.Kind}: no matching fill. {action.Reason}"));
                }
                else if (action.Kind == "stop_move")
                {
                    trades.Add(new(key, at, action.Kind, position?.Ticker ?? action.Ticker, action.Quantity ?? position?.Quantity,
                        action.Price, null, action.PreviousStop, action.Stop, null, action.Reason));
                }
                else
                {
                    details.Add(new(key, at, action.Kind ?? "check",
                        action.Ticker is null ? action.Reason : $"{action.Ticker}: {action.Reason}"));
                }
            }
        }
        foreach (var fill in unmatched.Values)
            trades.Add(FillRow(fill, positions.GetValueOrDefault(fill.PositionId), Local(fill.At)));

        foreach (var entry in await activity.Where(x => x.At >= start && x.At < end).OrderBy(x => x.Id).ToListAsync(ct))
            details.Add(new($"event:{entry.Id}", Local(entry.At), entry.Kind, owner.Viewer ? null : entry.Detail));
        foreach (var entry in await cash.Where(x => x.At >= start && x.At < end).OrderBy(x => x.Id).ToListAsync(ct))
            details.Add(new($"cash:{entry.Id}", Local(entry.At), entry.Kind, owner.Viewer ? null : entry.Note, entry.Amount));

        var tradesByDate = trades.OrderBy(t => t.At).ToLookup(t => DateOnly.FromDateTime(t.At.DateTime));
        var detailsByDate = details.OrderBy(d => d.At).ToLookup(d => DateOnly.FromDateTime(d.At.DateTime));
        return new(zone.Id, dates.Select(date => new PortfolioActivityDay(date,
            tradesByDate[date].ToArray(), detailsByDate[date].ToArray())).ToArray(), more ? dates[^1] : null);
    }

    private static string FillKind(PortfolioFill fill, PortfolioPosition? position)
    {
        var openingSide = position?.Direction == "short" ? "sell" : "buy";
        return fill.Side == openingSide ? "entry" : "exit";
    }

    private static PortfolioTradeRow FillRow(PortfolioFill fill, PortfolioPosition? position, DateTimeOffset at,
        SwingRunAction? action = null)
    {
        var kind = FillKind(fill, position);
        var entry = kind == "entry";
        var previousStop = !entry && position is { Origin: "swing", Status: "closed", CurrentStop: > 0 }
            ? position.CurrentStop : (decimal?)null;
        var initialStop = entry && position is { Origin: "swing", InitialStop: > 0 } ? position.InitialStop : (decimal?)null;
        return new(fill.Id.ToString(), at, kind, position?.Ticker ?? action?.Ticker,
            fill.Quantity, fill.Price, fill.Fee, action?.PreviousStop ?? previousStop, action?.Stop ?? initialStop,
            entry ? null : position?.RealizedPnl ?? action?.RealizedPnl, action?.Reason, action?.ReplacementReason);
    }

    private static SwingRunAction?[]? ReadActions(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<ActivityReceipt>(json, ReceiptOptions)?.Actions; }
        catch (JsonException) { return null; }
    }
}
