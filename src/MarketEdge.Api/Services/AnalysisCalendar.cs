using MarketEdge.Api.Models;
using static MarketEdge.Api.Services.IndexLevelCalculator;
using static MarketEdge.Api.Services.KiteRead;

namespace MarketEdge.Api.Services;

internal sealed record AnalysisCalendar(DateTimeOffset? DayTarget, string DayLabel, AnalysisSlot[] Slots)
{
    private static readonly (string Id, int Weight)[] Policies =
        [("W1", 5), ("W2", 10), ("M1", 20), ("M2", 35), ("M3", 50)];

    internal static bool IsSlot(string id) => Policies.Any(p => p.Id == id);

    internal sealed record Target(string Role, string Label, DateTimeOffset At, int Count);

    internal static Target[] Targets(AnalysisMarket market, AnalysisSlot slot)
    {
        if (market.DayTarget is not { } day || day <= market.Cutoff) return [];
        if (slot.TargetAt == day) return [new("day-expiry", market.DayLabel + " / Expiry", day, 1)];
        var first = new Target("day", market.DayLabel, day, 1);
        return slot.TargetAt is { } end && end > day && slot.Sessions is > 1
            ? [first, new("expiry", "Expiry", end, slot.Sessions.Value)] : [first];
    }

    internal static bool HasHours(OptionsExchangeSession? session) =>
        session is { IsTradingDay: true } && session.OpenTime < session.CloseTime;

    internal static bool Active(DateOnly expiry, DateTimeOffset now, OptionsExchangeSession? session)
    {
        var today = DateOnly.FromDateTime(now.Date);
        // Keep future OI visible when calendar coverage runs out, but never assume today's close.
        return expiry > today ? session?.IsTradingDay != false
            : expiry == today && HasHours(session) && TimeOnly.FromDateTime(now.DateTime) < session!.CloseTime;
    }

    internal static DateOnly?[] ListedDates(IEnumerable<Contract> listed, DateOnly today, List<string> warnings)
    {
        var dates = new DateOnly?[Policies.Length];
        var groups = listed.GroupBy(c => c.Expiry).OrderBy(g => g.Key).ToArray();
        if (groups.Length == 0) return dates;

        var first = new DateOnly(today.Year, today.Month, 1);
        if (groups[0].Key >= first.AddMonths(1)) first = first.AddMonths(1);
        for (var i = 0; i < 3; i++)
        {
            var month = first.AddMonths(i);
            var matches = groups.Where(g => g.Key >= month && g.Key < month.AddMonths(1) && g.All(c => c.Monthly))
                .ToArray();
            if (matches.Length == 1) dates[i + 2] = matches[0].Key;
            else warnings.Add($"Missing or ambiguous monthly expiry for {month:yyyy-MM}.");
        }

        // A monthly replaces a weekly in its cycle. Never fill a missing week with a remote monthly.
        var previous = today;
        for (var i = 0; i < Math.Min(2, groups.Length); i++)
        {
            var group = groups[i];
            if (group.Any(c => c.Monthly) && !dates.Contains(group.Key)) break;
            var nextWeekEnd = previous.AddDays(13 - ((int)previous.DayOfWeek + 6) % 7);
            if (group.Key > nextWeekEnd) break;
            dates[i] = previous = group.Key;
        }
        return dates;
    }

    internal static AnalysisCalendar Resolve(DateTimeOffset now, IReadOnlyDictionary<DateOnly, OptionsExchangeSession> sessions,
        DateOnly?[] dates)
    {
        var today = DateOnly.FromDateTime(now.Date);
        DateTimeOffset? day = null;
        var targets = new Dictionary<DateOnly, (DateTimeOffset Close, int Count)>();
        // Published calendars include explicit closures. Don't skip an unknown day or invent session counts.
        for (var date = today; sessions.TryGetValue(date, out var s); date = date.AddDays(1))
        {
            if (!s.IsTradingDay) continue;
            if (!HasHours(s)) break;
            var close = new DateTimeOffset(date.ToDateTime(s.CloseTime!.Value), Ist);
            if (close <= now) continue;
            day ??= close;
            targets.Add(date, (close, targets.Count + 1));
        }

        var slots = Policies.Select((policy, i) =>
        {
            if (dates[i] is not { } expiry)
                return new AnalysisSlot(policy.Id, policy.Weight, null, null, null, null, "No unambiguous active listing for this slot.");
            if (!targets.TryGetValue(expiry, out var target))
                return new AnalysisSlot(policy.Id, policy.Weight, null, null, null, null,
                    $"Exchange calendar incomplete through listed expiry {expiry:yyyy-MM-dd}.");
            var other = Array.FindIndex(dates, d => d == expiry);
            if (other == i) other = Array.LastIndexOf(dates, expiry);
            return new AnalysisSlot(policy.Id, policy.Weight, expiry, target.Close, target.Count,
                other == i ? null : Policies[other].Id, null);
        }).ToArray();
        return new(day, day?.Date == now.Date ? "Today" : "Next session", slots);
    }

    internal static DateTimeOffset? LastClose(DateTimeOffset now, IReadOnlyDictionary<DateOnly, OptionsExchangeSession> sessions)
    {
        for (var date = DateOnly.FromDateTime(now.Date); sessions.TryGetValue(date, out var s); date = date.AddDays(-1))
        {
            if (!s.IsTradingDay) continue;
            if (!HasHours(s)) return null;
            var close = new DateTimeOffset(date.ToDateTime(s.CloseTime!.Value), Ist);
            if (close <= now) return close;
        }
        return null;
    }

    internal static void CheckBoundary(DateTimeOffset start, DateTimeOffset end, OptionsExchangeSession? session)
    {
        var from = TimeOnly.FromDateTime(start.DateTime);
        var to = TimeOnly.FromDateTime(end.DateTime);
        bool Crossed(TimeOnly? boundary) => from < boundary && to >= boundary;
        if (start.Date != end.Date || end < start || Crossed(session?.OpenTime) || Crossed(session?.CloseTime))
            throw new InvalidOperationException("The exchange session changed during refresh. Retry for the new session.");
    }
}
