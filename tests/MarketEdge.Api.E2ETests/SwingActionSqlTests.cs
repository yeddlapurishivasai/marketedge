using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class SwingActionSqlTests
{
    [PortfolioSqlFact]
    public async Task OverlappingRequestsShareOneDurableReceiptAndProtectAnEmptyWatchlist()
    {
        var fixture = new SwingPortfolioPaperFlowFixture();
        var session = new DateOnly(2012, 1, 5);
        var open = new DateTimeOffset(2012, 1, 5, 3, 45, 0, TimeSpan.Zero);
        var window = open.AddMinutes(30);
        fixture.Clock.Now = window.AddMinutes(1);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var agent = owner with { PrincipalId = Guid.NewGuid() };
        var denied = owner with { PrincipalId = Guid.NewGuid() };
        Guid id;
        int revision;
        await using (var seed = fixture.Open())
        {
            var portfolio = await new PortfolioService(seed, fixture.Clock).CreateAsync(owner,
                new("Replay fixture", "india", 500m, "Fixture plan.", "model"), default);
            id = portfolio.Id;
            revision = portfolio.Revision;
            seed.Add(new PortfolioGrant(id, agent.PrincipalId, false, true));
            seed.Add(new PortfolioGrant(id, denied.PrincipalId, true, false));
            seed.Add(new PortfolioExchangeSession("india", session, open, open.AddHours(6.25), "fixture", open.AddDays(-1)));
            foreach (var ticker in new[] { "RAISE", "STOP", "QUEUE", "PENDING" })
            {
                var p = new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = id, Ticker = ticker,
                    Quantity = 1, Entry = 100, EntryCost = 100, InitialStop = 95, CurrentStop = 95,
                    OpenedAt = open.AddDays(-1) };
                seed.Add(p);
                seed.Add(new PortfolioCashEntry(Guid.NewGuid(), id, Guid.NewGuid(), "entry", -100, p.OpenedAt, ticker));
                if (ticker is "QUEUE" or "PENDING")
                    seed.Add(new PortfolioCommand { Id = Guid.NewGuid(), PortfolioId = id, PositionId = p.Id,
                        RequestId = Guid.NewGuid(), At = open });
            }
            await seed.SaveChangesAsync();
        }

        async Task<SwingRunResult> Run(PortfolioTickRequest request, PortfolioActor? actor = null)
        {
            // Deliberately independent connection/context/service per invocation (including retry).
            await using var db = fixture.Open();
            return (SwingRunResult)await new PortfolioService(db, fixture.Clock)
                .ExecuteTickAsync(actor ?? agent, id, request, false, new SwingPortfolioContextService(db), default);
        }
        var scheduled = new PortfolioTickRequest(Guid.NewGuid(), revision, "morning",
            [new("RAISE", 106, window, "zerodha"), new("STOP", 94, window, "zerodha"),
             new("QUEUE", 99, window, "zerodha"), new("PENDING", 90, window.AddMinutes(-5), "zerodha")], null, window);
        var manual = scheduled with { RequestId = Guid.NewGuid(), Slot = "intraday" };
        var concurrent = await Task.WhenAll(Run(manual), Run(scheduled));
        var first = Assert.Single(concurrent, x => x.Status == "processed");
        var replay = Assert.Single(concurrent, x => x.Status == "already_processed");
        Assert.Equal(JsonSerializer.Serialize(first with { Status = replay.Status }), JsonSerializer.Serialize(replay));
        Assert.Equal(window, first.WindowStart);
        Assert.Contains(first.Actions, a => a.Kind == "stop_move" && a.Ticker == "RAISE" && a.PreviousStop == 95 && a.Stop == 100);
        Assert.Contains(first.Actions, a => a.Kind == "exit" && a.Ticker == "STOP" && a.Reason == "stop_exit");
        Assert.Contains(first.Actions, a => a.Kind == "exit" && a.Ticker == "QUEUE" && a.Reason == "user_close");
        Assert.Contains(first.Actions, a => a.Kind == "skip" && a.Ticker == "PENDING" && a.Reason == "no_fresh_holding_mark");
        var retry = await Run(manual with { RequestId = Guid.NewGuid(), Revision = -1, Observations = [] });
        Assert.Equal(JsonSerializer.Serialize(replay), JsonSerializer.Serialize(retry));
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(() => Run(manual, denied))).Status);

        var next = window.AddMinutes(5);
        fixture.Clock.Now = next;
        // A delayed retry of the original request is a replay, never a new candle.
        Assert.Equal(first.RunId, (await Run(scheduled with { RequestId = Guid.NewGuid() })).RunId);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Run(manual with
            { RequestId = Guid.NewGuid(), WindowStart = next }))).Status);
        var nextRequest = manual with { RequestId = Guid.NewGuid(), Revision = first.Revision, WindowStart = next,
            Observations = [new("RAISE", 99, next, "zerodha"), new("PENDING", 101, next, "zerodha")] };
        var second = await Run(nextRequest);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Equal(2, second.Actions.Count(a => a.Kind == "exit"));
        Assert.Equal("already_processed", (await Run(nextRequest)).Status);
        await using (var db = fixture.Open())
        {
            Assert.Equal(2, await db.Set<PortfolioTick>().CountAsync(x => x.PortfolioId == id));
            Assert.Equal(4, await db.Set<PortfolioFill>().CountAsync(x => x.PortfolioId == id));
            Assert.Equal(1, await db.Set<PortfolioActivity>().CountAsync(x => x.PortfolioId == id && x.Kind == "stop_raised"));
            Assert.Equal(2, await db.Set<PortfolioCommand>().CountAsync(x => x.PortfolioId == id && x.Status == "completed"));
            Assert.Equal(second.Revision, (await db.Set<PaperPortfolio>().SingleAsync(x => x.Id == id)).Revision);
        }
        fixture.Clock.Now = open.AddHours(6.25);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Run(nextRequest))).Status);
        fixture.Clock.Now = open.AddDays(1).AddMinutes(30);
        Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(() => Run(manual))).Status);
    }

    [PortfolioSqlFact]
    public async Task ServerUsesVerifiedSessionSlotsIncludingUsDstAndEarlyCloses()
    {
        var fixture = new SwingPortfolioPaperFlowFixture();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var agent = owner with { PrincipalId = Guid.NewGuid() };
        foreach (var (market, date, openHour, openMinute, duration) in new[] {
            ("us", "2013-01-03", 14, 30, 390), ("us", "2013-07-02", 13, 30, 390),
            ("us", "2013-07-03", 13, 30, 210), ("india", "2013-01-03", 3, 45, 375),
            ("india", "2013-01-04", 3, 45, 180) })
        {
            var day = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture);
            var open = new DateTimeOffset(day.ToDateTime(new(openHour, openMinute)), TimeSpan.Zero);
            var close = open.AddMinutes(duration);
            fixture.Clock.Now = open;
            await using var seed = fixture.Open();
            var portfolio = await new PortfolioService(seed, fixture.Clock).CreateAsync(owner,
                new("Session slots", market, 1000m, "Fixture plan.", "model"), default);
            seed.Add(new PortfolioGrant(portfolio.Id, agent.PrincipalId, false, true));
            seed.Add(new PortfolioExchangeSession(market, day, open, close, "fixture", open.AddDays(-1)));
            await seed.SaveChangesAsync();
            var revision = portfolio.Revision;
            foreach (var (slot, start) in new[] { ("morning", open.AddMinutes(30)), ("afternoon", close.AddMinutes(-30)) })
            {
                var req = new PortfolioTickRequest(Guid.NewGuid(), revision, slot, [], null);
                async Task<SwingRunResult> Run()
                {
                    await using var db = fixture.Open();
                    return (SwingRunResult)await new PortfolioService(db, fixture.Clock).ExecuteTickAsync(agent,
                        portfolio.Id, req, false, new SwingPortfolioContextService(db), default);
                }
                fixture.Clock.Now = start.AddSeconds(-1);
                Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(Run)).Status);
                fixture.Clock.Now = start.AddMinutes(5);
                Assert.Equal(409, (await Assert.ThrowsAsync<PortfolioError>(Run)).Status);
                fixture.Clock.Now = start;
                var result = await Run();
                Assert.Equal(start, result.WindowStart);
                revision = result.Revision;
            }
        }
    }
}
