using System.Text.Json;
using System.Text.Json.Serialization;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtendPortfolioCalendar(DateOnly Through);
public sealed record PortfolioCalendarStatus(Guid PortfolioId, string Market, DateOnly Today, DateOnly MaxThrough,
    DateOnly? VerifiedThrough, int FutureSessions, int RequiredSessions, bool WatchlistReady);
public sealed record PortfolioCalendarExtension(PortfolioCalendarStatus Calendar, int Added);

public sealed partial class PortfolioService
{
    private async Task<PaperPortfolio> OwnedCalendarPortfolioAsync(PortfolioActor owner, Guid id, CancellationToken ct)
    {
        var book = await Owned(owner).AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && !p.Archived, ct)
            ?? throw Missing();
        RequireLegacyMonitorStrategy(book);
        return book;
    }

    private static DateOnly CalendarToday(PaperPortfolio book, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(
            book.Market == "india" ? "Asia/Kolkata" : "America/New_York")).DateTime);

    public async Task<PortfolioCalendarStatus> ReadCalendarSettingsAsync(PortfolioActor owner, Guid id, CancellationToken ct) =>
        await CalendarSettingsAsync(await OwnedCalendarPortfolioAsync(owner, id, ct), ct);

    private async Task<PortfolioCalendarStatus> CalendarSettingsAsync(PaperPortfolio book, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = CalendarToday(book, now);
        var verified = Calendar(book).Where(s => s.VerifiedAt <= now);
        var through = await verified.MaxAsync(s => (DateOnly?)s.Date, ct);
        var future = await verified.CountAsync(s => s.Open > now, ct);
        var next = await verified.Where(s => s.Open > now).MinAsync(s => (DateTimeOffset?)s.Open, ct);
        var previous = await verified.Where(s => s.Close <= now).MaxAsync(s => (DateTimeOffset?)s.Close, ct);
        return new(book.Id, book.Market, today, today.AddDays(180), through, future, 10,
            future >= 10 && next <= now.AddDays(10) && previous >= now.AddDays(-10));
    }

    public async Task<PortfolioCalendarExtension> ExtendCalendarAsync(PortfolioActor owner, Guid id,
        ExtendPortfolioCalendar request, IOfficialExchangeCalendar official, CancellationToken ct)
    {
        var book = await OwnedCalendarPortfolioAsync(owner, id, ct);
        var today = CalendarToday(book, clock.GetUtcNow());
        if (request.Through < today || request.Through > today.AddDays(180))
            throw Invalid("Choose an end date from today through the next 180 days.");
        var from = today.AddDays(-14);
        var sessions = await official.ReadAsync(book.Market, from, request.Through, ct);
        if (sessions.Count == 0 || sessions.Any(s => s.Market != book.Market || s.Date < from ||
            s.Date > request.Through || s.Open >= s.Close || string.IsNullOrWhiteSpace(s.Source) || s.Source.Length > 200) ||
            sessions.Select(s => s.Date).Distinct().Count() != sessions.Count)
            throw new PortfolioError(503, "The official exchange calendar could not be verified. No dates were added.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The import is market-wide reference data, not a per-book trading mutation.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={("portfolio-calendar:" + book.Market)},
                @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000;
            IF @result < 0 THROW 51003, 'Calendar extension is busy. Retry later.', 1;
            """, ct);
        book = await OwnedCalendarPortfolioAsync(owner, id, ct);
        var existing = await Calendar(book).Where(s => s.Date >= from && s.Date <= request.Through).ToArrayAsync(ct);
        var byDate = sessions.ToDictionary(s => s.Date);
        if (existing.Any(s => !byDate.TryGetValue(s.Date, out var officialSession) ||
            s.Open != officialSession.Open || s.Close != officialSession.Close))
            throw Conflict("The official calendar differs from saved sessions. No dates were changed; an administrator must review the difference.");
        var dates = existing.Select(s => s.Date).ToHashSet();
        var added = sessions.Where(s => !dates.Contains(s.Date)).ToArray();
        if (added.Length != 0)
        {
            var json = JsonSerializer.Serialize(added.Select(s => new {
                market = s.Market, date = s.Date, open = s.Open, close = s.Close, source = s.Source
            }));
            await db.Database.ExecuteSqlInterpolatedAsync($"EXEC [portfolio].[ImportExchangeSessions] @Sessions={json}", ct);
            Event(book, owner, "calendar_extended",
                FormattableString.Invariant($"Verified {book.Market} exchange calendar through {request.Through:yyyy-MM-dd}; added {added.Length} sessions. No workflow dispatched."),
                clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(await CalendarSettingsAsync(book, ct), added.Length);
    }
}
