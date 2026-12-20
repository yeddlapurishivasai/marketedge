using System.Security.Claims;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class PortfolioActivityTests
{
    private readonly PortfolioActor owner = new(Guid.NewGuid(), Guid.NewGuid());

    private PaperPortfolio Book(string market = "india") => new()
    {
        Id = Guid.NewGuid(), TenantId = owner.TenantId, OwnerId = owner.PrincipalId, Name = "Paper",
        Market = market, Currency = market == "india" ? "INR" : "USD"
    };

    [Fact]
    public async Task OnlyDelegatedOwnerCanReadIncludingArchivedHistory()
    {
        await using var db = DbContextFactory.Create();
        var book = Book();
        book.Archived = true;
        db.Add(book);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Portfolios:Enabled"] = "true" }).Build();
        var controller = new PortfoliosController(new(db, TimeProvider.System), config, Mock.Of<IHostEnvironment>(),
            new AuthOptions { Enabled = true }) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        void Identity(Guid tenant, Guid principal, string scope) =>
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("tid", tenant.ToString()), new Claim("oid", principal.ToString()), new Claim("scp", scope)], "test"));
        Task<PortfolioActivityPage> Read() => controller.Activity(book.Id, default);

        Assert.Equal(401, (await Assert.ThrowsAsync<PortfolioError>(Read)).Status);
        Identity(owner.TenantId, owner.PrincipalId, "other");
        Assert.Equal(403, (await Assert.ThrowsAsync<PortfolioError>(Read)).Status);
        Identity(Guid.NewGuid(), owner.PrincipalId, "access_as_user");
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(Read)).Status);
        Identity(owner.TenantId, Guid.NewGuid(), "access_as_user");
        Assert.Equal(404, (await Assert.ThrowsAsync<PortfolioError>(Read)).Status);
        Identity(owner.TenantId, owner.PrincipalId, "access_as_user");
        Assert.Empty((await Read()).Days);
        Assert.Equal(400, (await Assert.ThrowsAsync<PortfolioError>(() => controller.Activity(book.Id, default, days: 8))).Status);
    }

    [Fact]
    public async Task ReceiptOrderAndStopsArePreservedWhileEachFillIsCountedOnceByPositionAndRequest()
    {
        await using var db = DbContextFactory.Create();
        var book = Book();
        var request = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-10-01T04:30:00Z");
        var old = new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = book.Id, Ticker = "SAME", Status = "closed",
            Quantity = 5, InitialStop = 9, CurrentStop = 11, RealizedPnl = -1.2m };
        var next = new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = book.Id, Ticker = "SAME", Quantity = 2 };
        var actions = new SwingRunAction[]
        {
            new("skip", "hold", old.Ticker, old.Id),
            new("stop_move", "protect_profit", old.Ticker, old.Id, Price: 10.5m, PreviousStop: 9, Stop: 11),
            new("exit", "stop_exit", old.Ticker, old.Id),
            new("entry", "within_entry_band", next.Ticker, next.Id, Stop: 8),
            new("entry", "duplicate", next.Ticker, next.Id),
            new("entry", "wrong_request", old.Ticker, old.Id),
            new("skip", "no_fresh_entry_mark", "BLOCKED")
        };
        var session = new DateOnly(2026, 10, 1);
        db.AddRange(book, old, next,
            new PortfolioTick(book.Id, request, session, "manual", at, null,
                JsonSerializer.Serialize(new SwingRunResult("processed", request, session, null, "manual", 1, actions))),
            new PortfolioFill(Guid.NewGuid(), book.Id, next.Id, request, "buy", 2, 13, .026m, "broker", at, at),
            new PortfolioFill(Guid.NewGuid(), book.Id, old.Id, request, "sell", 5, 10.5m, .0525m, "broker", at, at),
            new PortfolioFill(Guid.NewGuid(), book.Id, old.Id, Guid.NewGuid(), "buy", 5, 10.7m, .0535m,
                "broker", at.AddHours(-1), at.AddHours(-1)),
            new PortfolioActivity(Guid.NewGuid(), book.Id, owner.PrincipalId, "stop_raised", "SAME: 999", at));
        await db.SaveChangesAsync();

        var day = Assert.Single((await new PortfolioService(db, TimeProvider.System)
            .ReadActivityAsync(owner, book.Id, null, 3, default)).Days);
        Assert.Collection(day.Trades,
            first => { Assert.Equal("entry", first.Kind); Assert.Null(first.Reason); Assert.Equal(9, first.Stop); },
            move =>
            {
                Assert.Equal("stop_move", move.Kind);
                Assert.Equal((9m, 11m, 5), (move.PreviousStop, move.Stop, move.Quantity));
                Assert.Null(move.Fee);
            },
            exit =>
            {
                Assert.Equal(("exit", "stop_exit"), (exit.Kind, exit.Reason));
                Assert.Equal((10.5m, .0525m, -1.2m), (exit.Price, exit.Fee, exit.RealizedPnl));
            },
            entry =>
            {
                Assert.Equal(("entry", "within_entry_band"), (entry.Kind, entry.Reason));
                Assert.Equal((2, 13m, .026m, 8m), (entry.Quantity, entry.Price, entry.Fee, entry.Stop));
            });
        Assert.Contains(day.Details, d => d.Detail == "SAME: 999");
        Assert.Contains(day.Details, d => d.Detail == "BLOCKED: no_fresh_entry_mark");
        Assert.DoesNotContain(day.Details, d => d.Detail?.Contains("hold") == true);
    }

    [Fact]
    public async Task LegacyShortFillsSurviveMissingAndUnreadableReceiptsWithoutInferringStops()
    {
        await using var db = DbContextFactory.Create();
        var book = Book("us");
        var at = DateTimeOffset.Parse("2026-11-01T05:59:00Z");
        var close = at.AddMinutes(2);
        var session = new DateOnly(2026, 11, 1);
        var shortPosition = new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = book.Id, Ticker = "SHORT",
            Status = "closed", Origin = "agent", Direction = "short", Quantity = 1, RealizedPnl = 2 };
        var openId = Guid.NewGuid();
        var closeId = Guid.NewGuid();
        db.AddRange(book, shortPosition,
            new PortfolioFill(Guid.NewGuid(), book.Id, shortPosition.Id, openId, "sell", 1, 17, 0, "simulated", at, at),
            new PortfolioFill(Guid.NewGuid(), book.Id, shortPosition.Id, closeId, "buy", 1, 15, 0, "simulated", close, close),
            new PortfolioTick(book.Id, openId, session, "manual", at, null, null),
            new PortfolioTick(book.Id, closeId, session, "manual", close, null, """{"Actions":"unknown"}"""),
            new PortfolioActivity(Guid.NewGuid(), book.Id, owner.PrincipalId, "stop_raised", "SHORT: 100", at));
        await db.SaveChangesAsync();

        var day = Assert.Single((await new PortfolioService(db, TimeProvider.System)
            .ReadActivityAsync(owner, book.Id, null, 1, default)).Days);
        Assert.Equal(session, day.Date);
        Assert.Collection(day.Trades,
            entry => { Assert.Equal("entry", entry.Kind); Assert.Equal(TimeSpan.FromHours(-4), entry.At.Offset); },
            exit =>
            {
                Assert.Equal("exit", exit.Kind);
                Assert.Equal(TimeSpan.FromHours(-5), exit.At.Offset);
                Assert.Equal(2, exit.RealizedPnl);
            });
        Assert.All(day.Trades, row => { Assert.Null(row.Reason); Assert.Null(row.Stop); Assert.Null(row.PreviousStop); });
    }

    [Theory]
    [InlineData("india", "2026-03-07T18:30:00Z", 24)]
    [InlineData("us", "2026-03-08T05:00:00Z", 23)]
    public async Task PageCursorsDoNotSplitBusyLocalDaysOrSkipSparseOlderHistory(string market, string midnight, int hours)
    {
        await using var db = DbContextFactory.Create();
        var book = Book(market);
        var other = Book(market);
        var start = DateTimeOffset.Parse(midnight);
        var next = start.AddHours(hours);
        var day = new DateOnly(2026, 3, 8);
        db.AddRange(book, other,
            new PortfolioCashEntry(Guid.NewGuid(), book.Id, Guid.NewGuid(), "opening", 500, start.AddDays(-20), null),
            new PortfolioActivity(Guid.NewGuid(), book.Id, owner.PrincipalId, "position_voided", "OLD", start.AddTicks(-1)),
            new PortfolioCashEntry(Guid.NewGuid(), book.Id, Guid.NewGuid(), "deposit", 1, next.AddTicks(-1), "last"),
            new PortfolioTick(book.Id, Guid.NewGuid(), day, "manual", next, null,
                """{"actions":[{"kind":"stop_move","reason":"protect_profit","ticker":"FIRST","stop":7}]}"""),
            new PortfolioActivity(Guid.NewGuid(), other.Id, owner.PrincipalId, "settings", "unrelated", next.AddDays(1)));
        for (var i = 0; i < 125; i++)
            db.Add(new PortfolioActivity(Guid.NewGuid(), book.Id, owner.PrincipalId, "watchlist_added", $"{i}", start.AddMinutes(i)));
        await db.SaveChangesAsync();

        var service = new PortfolioService(db, TimeProvider.System);
        var page = await service.ReadActivityAsync(owner, book.Id, null, 2, default);
        Assert.Collection(page.Days,
            latest => { Assert.Equal(day.AddDays(1), latest.Date); Assert.Equal("FIRST", Assert.Single(latest.Trades).Ticker); },
            busy =>
            {
                Assert.Equal(day, busy.Date);
                Assert.Equal(126, busy.Details.Count);
                Assert.Equal("0", busy.Details[0].Detail);
                Assert.Equal("last", busy.Details[^1].Detail);
            });
        Assert.Equal(day, page.NextBefore);
        var older = await service.ReadActivityAsync(owner, book.Id, page.NextBefore, 2, default);
        Assert.Collection(older.Days,
            prior => Assert.Equal("position_voided", Assert.Single(prior.Details).Kind),
            first => Assert.Equal(500, Assert.Single(first.Details).Amount));
        Assert.Null(older.NextBefore);
    }
}
