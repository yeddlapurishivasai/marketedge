using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

public sealed class SimulatedPositionSqlTests
{
    private static readonly DateTimeOffset Now = new(2010, 3, 10, 4, 30, 0, TimeSpan.Zero);
    private static OpenSimulatedPositionRequest Open(string symbol = "Unlisted contract / Jun-30") =>
        new(Guid.NewGuid(), symbol, "option", "long", 2, 100, 3.75m, Now, "simulated");
    private static CloseSimulatedPositionRequest Close(decimal price = 4.50m) => new(Guid.NewGuid(), price, Now, "simulated");

    private sealed class Book
    {
        private readonly SwingPortfolioPaperFlowFixture fixture = new(sharedMemoryOnly: true);
        public readonly PortfolioActor Owner = new(Guid.NewGuid(), Guid.NewGuid());
        public PortfolioActor Agent => new(Owner.TenantId, agentId);
        private readonly Guid agentId = Guid.NewGuid();
        public Guid Id { get; private set; }
        public async Task<T> Run<T>(Func<PortfolioService, MarketEdgeDbContext, Task<T>> action)
        {
            await using var db = fixture.Open();
            return await action(new PortfolioService(db, fixture.Clock), db);
        }
        public async Task Init(decimal cash = 1200m)
        {
            fixture.Clock.Now = Now;
            Id = (await Run((s, _) => s.CreateAsync(Owner, new("Simulated positions", "india", cash, "Paper test.", "fixture"), default))).Id;
        }
        public Task Grant(PortfolioGrantRequest grant, PortfolioActor? who = null) =>
            Run(async (s, _) => { await s.SetGrantAsync(Owner, Id, (who ?? Agent).PrincipalId, grant, default); return true; });
        public Task<SimulatedPositionResult> Enter(OpenSimulatedPositionRequest r) => Run((s, _) => s.OpenPositionAsync(Agent, Id, r, default));
        public Task<SimulatedPositionResult> Exit(Guid pos, CloseSimulatedPositionRequest r) => Run((s, _) => s.ClosePositionAsync(Agent, Id, pos, r, default));
        public Task<SimulatedMarkResult> Mark(Guid pos, CloseSimulatedPositionRequest r) => Run((s, _) => s.UpdatePositionAsync(Agent, Id, pos, r, default));
        public Task<AgentPositionList> Read() => Run((s, _) => s.ReadPositionsAsync(Agent, Id, default));
        public Task<PortfolioSummary> Summary() => Run(async (s, _) => Assert.Single(await s.ListAsync(Owner, default)));
        public void Advance() => fixture.Clock.Now = Now.AddHours(1);
    }

    private static async Task Fails(int status, Func<Task> call) => Assert.Equal(status, (await Assert.ThrowsAsync<PortfolioError>(call)).Status);

    [PortfolioSqlFact]
    public async Task OldGrantsConferNothingAndEachOperationRequiresTheExactPrincipalPortfolioTenantAndCapability()
    {
        var book = new Book();
        await book.Init();
        // Simulates a grant written by a pre-positions client, exercising the DACPAC defaults.
        await book.Run((_, db) => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT portfolio.Grants (PortfolioId, PrincipalId, CanPlan, CanExecute) VALUES ({book.Id}, {book.Agent.PrincipalId}, 0, 1)"));
        var r = Open();
        await Fails(404, () => book.Read());
        await Fails(404, () => book.Enter(r));
        await book.Grant(new(true, false));
        await Fails(404, () => book.Enter(r));
        await Fails(404, () => book.Exit(Guid.NewGuid(), Close()));
        await book.Grant(new(false, false, CanReadPositions: true));
        Assert.Empty((await book.Read()).Positions);
        await Fails(404, () => book.Enter(r));
        await book.Grant(new(false, false, CanOpenPositions: true));
        var open = await book.Enter(r);
        await Fails(404, () => book.Read());
        await Fails(404, () => book.Exit(open.PositionId, Close()));
        var other = book.Agent with { PrincipalId = Guid.NewGuid() };
        await Fails(404, () => book.Run((s, _) => s.OpenPositionAsync(other, book.Id, r, default)));
        await book.Grant(new(false, false, CanOpenPositions: true), other);
        await Fails(409, () => book.Run((s, _) => s.OpenPositionAsync(other, book.Id, r, default))); // replay bound to actor
        await book.Grant(new(false, false, CanReadPositions: true, CanClosePositions: true));
        await Fails(404, () => book.Enter(r)); // replay cannot bypass a revoked grant
        var foreignTenant = book.Agent with { TenantId = Guid.NewGuid() };
        var close = Close();
        await Fails(404, () => book.Run((s, _) => s.ReadPositionsAsync(foreignTenant, book.Id, default)));
        await Fails(404, () => book.Run((s, _) => s.ClosePositionAsync(foreignTenant, book.Id, open.PositionId, close, default)));
        var otherId = (await book.Run((s, _) => s.CreateAsync(book.Owner, new("Other", "us", 100, "test", "fixture"), default))).Id;
        await Fails(404, () => book.Run((s, _) => s.ReadPositionsAsync(book.Agent, otherId, default)));
        await book.Run(async (s, _) =>
        {
            await s.SetGrantAsync(book.Owner, otherId, book.Agent.PrincipalId, new(false, false, CanClosePositions: true), default);
            return true;
        });
        await Fails(404, () => book.Run((s, _) => s.ClosePositionAsync(book.Agent, otherId, open.PositionId, close, default)));
        await book.Exit(open.PositionId, close);
        await book.Grant(new(false, false));
        await Fails(404, () => book.Read());
    }

    [PortfolioSqlFact]
    public async Task LongOptionsAndShortFuturesReserveFullNotionalAndSettleSignedMultipliedPnl()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, false, true, true, true));
        var longOpen = Open();
        var a = await book.Enter(longOpen);
        var b = await book.Enter(Open() with { InstrumentType = "future", Direction = "short", Quantity = 3, ContractMultiplier = 50, Price = 2m });
        var list = await book.Read();
        Assert.Equal(150m, list.Cash);
        Assert.Equal(2, list.Positions.Count);
        Assert.All(list.Positions, p => Assert.Equal(0m, p.UnrealizedPnl));
        var summary = await book.Summary();
        Assert.Equal(1200m, summary.Equity);
        Assert.True(summary.HasUnboundedOpenRisk);
        Assert.Equal(0m, summary.TotalOpenRiskAmount);
        Assert.Equal(1050m, summary.AgentReservedCapital);
        Assert.Null(list.Positions.Single(p => p.Id == b.PositionId).OpenRiskAmount);
        Assert.Equal(750m, list.Positions.Single(p => p.Id == a.PositionId).OpenRiskAmount);
        var close = Close();
        var settled = await book.Exit(a.PositionId, close);
        Assert.Equal(900m, settled.CashDelta);
        Assert.Equal(150m, settled.RealizedPnl);
        var cover = await book.Run((s, _) => s.OwnerCloseSimulatedAsync(book.Owner, book.Id, b.PositionId, Close(1.25m), default));
        Assert.Equal(412.50m, cover.CashDelta);
        Assert.Equal(112.50m, cover.RealizedPnl);
        Assert.Empty((await book.Read()).Positions);
        var end = await book.Summary();
        Assert.Equal(1462.50m, end.Equity);
        Assert.Equal(end.Equity, end.Cash);
        Assert.Equal(262.50m, end.RealizedPnl);
        Assert.Equal(0m, end.TotalOpenRiskAmount);
        Assert.Equal(0m, end.AgentReservedCapital);
        book.Advance(); // Replay the original response even after close and freshness expiry.
        Assert.Equal(a, await book.Enter(longOpen));
        Assert.Equal(settled, await book.Exit(a.PositionId, close));
        await Fails(409, () => book.Exit(a.PositionId, close with { Price = 5 }));
        await Fails(409, () => book.Exit(b.PositionId, close));
        await Fails(409, () => book.Exit(b.PositionId, close with { RequestId = longOpen.RequestId }));
        await book.Run(async (_, db) =>
        {
            var fills = await db.Set<PortfolioFill>().Where(f => f.PortfolioId == book.Id).ToListAsync();
            Assert.Equal(4, fills.Count);
            Assert.Equal("buy", fills.Single(f => f.RequestId == a.RequestId).Side);
            Assert.Equal("sell", fills.Single(f => f.RequestId == b.RequestId).Side);
            Assert.Equal("buy", fills.Single(f => f.RequestId == cover.RequestId).Side);
            Assert.All(fills, f => { Assert.Equal(0, f.Fee); Assert.Equal("simulated", f.Source); Assert.Equal(Now, f.ObservedAt); });
            Assert.Equal(4, await db.Set<PortfolioActivity>().CountAsync(x => x.PortfolioId == book.Id && x.Kind.StartsWith("simulated_")));
            return true;
        });
    }

    [PortfolioSqlFact]
    public async Task ConcurrentDuplicateAndCompetingOpensNeverDoubleSpendOrLeavePartialWrites()
    {
        var book = new Book();
        await book.Init(1500m);
        await book.Grant(new(false, false, true, true, true));
        var r = Open();
        var duplicates = await Task.WhenAll(book.Enter(r), book.Enter(r));
        Assert.Equal(duplicates[0], duplicates[1]);
        await Fails(409, () => book.Enter(r with { Direction = "short" }));
        await Fails(409, () => book.Enter(r with { ObservedAt = Now.AddSeconds(-1) }));
        await Fails(409, () => book.Enter(r with { Symbol = "Another symbol" }));
        async Task<int> Attempt()
        {
            try { await book.Enter(Open()); return 200; }
            catch (PortfolioError error) { return error.Status; }
        }
        Assert.Equal(new[] { 200, 409 }, (await Task.WhenAll(Attempt(), Attempt())).Order().ToArray());
        var open = await book.Read();
        Assert.Equal(0m, open.Cash);
        Assert.Equal(2, open.Positions.Count);
        await book.Run(async (_, db) =>
        {
            Assert.Equal(2, await db.Set<PortfolioCashEntry>().CountAsync(x => x.PortfolioId == book.Id && x.Kind == "simulated_open"));
            Assert.Equal(2, await db.Set<PortfolioFill>().CountAsync(x => x.PortfolioId == book.Id));
            Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(x => x.PortfolioId == book.Id && x.Kind == "simulated_open"));
            return true;
        });
    }

    [PortfolioSqlFact]
    public async Task FreshBoundedPricesAndFullShortLossSettlementPermitDebtButNotNewRiskOrWithdrawals()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, false, true, true, true));
        var r = Open() with { Direction = "short" };
        foreach (var bad in new[] { r with { ObservedAt = Now.AddMinutes(-16) }, r with { ObservedAt = Now.AddSeconds(1) },
            r with { Source = "live" }, r with { RequestId = Guid.Empty }, r with { Price = 0m }, r with { Price = 0.0000001m },
            r with { Quantity = 0 }, r with { ContractMultiplier = 1_000_001 }, r with { InstrumentType = "stock" },
            r with { InstrumentType = "swap" }, r with { Direction = "flat" }, r with { Symbol = new string('A', 81) },
            r with { Symbol = "bad\nsymbol" }, r with { Price = 1_000_000_000, Quantity = 1_000_000, ContractMultiplier = 1_000_000 } })
            await Fails(400, () => book.Enter(bad));
        Assert.Equal(1200m, (await book.Read()).Cash);
        var opened = await book.Enter(r);
        await Fails(400, () => book.Exit(opened.PositionId, Close() with { ObservedAt = Now.AddMinutes(-1) }));
        var close = Close(30m);
        var result = await book.Exit(opened.PositionId, close);
        Assert.Equal(-5250m, result.RealizedPnl);
        Assert.Equal(-4500m, result.CashDelta);
        Assert.Equal(result, await book.Exit(opened.PositionId, close));
        var after = await book.Summary();
        Assert.Equal(-4050m, after.Cash);
        Assert.Equal(-4050m, after.Equity);
        Assert.Equal(-5250m, after.RealizedPnl);
        Assert.False(after.HasUnboundedOpenRisk);
        await Fails(409, () => book.Enter(Open()));
        Task<PortfolioSummary> Capital(decimal amount) => book.Run((s, _) =>
            s.AdjustAsync(book.Owner, book.Id, new(amount, Guid.NewGuid(), "cash recovery"), default));
        await Fails(409, () => Capital(-1m));
        Assert.Equal(-3050m, (await Capital(1000m)).Cash);
        await Fails(409, () => book.Enter(Open()));
        Assert.Equal(950m, (await Capital(4000m)).Cash);
        Assert.Equal("open", (await book.Enter(Open())).Status);
    }

    [PortfolioSqlFact]
    public async Task ValidExtremeShortExitPersistsFullSignedSettlementBeyondEntryBalanceRange()
    {
        var book = new Book();
        await book.Init(1_000_000m);
        await book.Grant(new(false, false, true, true, true));
        var opened = await book.Enter(Open() with {
            Price = 0.000001m, Quantity = 1_000_000, ContractMultiplier = 1_000_000, Direction = "short"
        });
        var settled = await book.Exit(opened.PositionId, Close(1_000_000_000m));
        var exitNotional = 1_000_000_000m * 1_000_000m * 1_000_000m;
        Assert.Equal(1_000_000m - exitNotional, settled.RealizedPnl);
        Assert.Equal(2_000_000m - exitNotional, (await book.Summary()).Cash);
    }

    [PortfolioSqlFact]
    public async Task MarksAreSeparatelyGrantedPayloadBoundAndCannotChangeCashOrFillTerms()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, false, true, true, true));
        var opening = Open() with { ObservedAt = Now.AddMinutes(-4), Direction = "short" };
        var opened = await book.Enter(opening);
        var mark = Close(25m) with { ObservedAt = Now.AddMinutes(-3) };
        await Fails(404, () => book.Mark(opened.PositionId, mark));
        var before = await book.Summary();
        await book.Grant(new(false, false, CanUpdatePositions: true));
        await Fails(404, () => book.Read());
        await Fails(404, () => book.Exit(opened.PositionId, Close()));
        await Fails(409, () => book.Mark(opened.PositionId, mark with { RequestId = opening.RequestId }));
        var receipts = await Task.WhenAll(book.Mark(opened.PositionId, mark), book.Mark(opened.PositionId, mark));
        Assert.Equal(receipts[0], receipts[1]);
        var marked = await book.Summary();
        Assert.Equal(before.Cash, marked.Cash);
        Assert.Equal(before.AgentReservedCapital, marked.AgentReservedCapital);
        Assert.Equal(before.RealizedPnl, marked.RealizedPnl);
        Assert.Equal(-3050m, marked.Equity); // 450 cash + (2*750 reserve - 25*200 marked notional)
        Assert.Equal(before.Revision + 2, marked.Revision); // one grant change, one successful mark
        await Fails(409, () => book.Mark(Guid.NewGuid(), mark));
        await Fails(409, () => book.Mark(opened.PositionId, mark with { RequestId = Guid.NewGuid(), Price = 3 }));
        await Fails(409, () => book.Mark(opened.PositionId, mark with { RequestId = Guid.NewGuid(), ObservedAt = Now.AddMinutes(-4) }));
        await Fails(400, () => book.Mark(opened.PositionId, Close() with { ObservedAt = Now.AddMinutes(-16) }));
        var other = book.Agent with { PrincipalId = Guid.NewGuid() };
        await book.Grant(new(false, false, CanUpdatePositions: true), other);
        await Fails(409, () => book.Run((s, _) => s.UpdatePositionAsync(other, book.Id, opened.PositionId, mark, default)));
        await Fails(404, () => book.Run((s, _) => s.UpdatePositionAsync(book.Agent with { TenantId = Guid.NewGuid() },
            book.Id, opened.PositionId, mark, default)));
        await book.Grant(new(false, false, true, true, true, true));
        var zero = await book.Mark(opened.PositionId, Close(0m) with { ObservedAt = Now.AddMinutes(-1) });
        Assert.Equal(0m, zero.Price);
        Assert.Equal(receipts[0], await book.Mark(opened.PositionId, mark));
        var p = Assert.Single((await book.Read()).Positions);
        Assert.Equal(0m, p.LastPrice);
        Assert.Equal(750m, p.UnrealizedPnl);
        Assert.Equal(2, p.Quantity);
        Assert.Equal(3.75m, p.Entry);
        await Fails(409, () => book.Enter(opening with { RequestId = mark.RequestId }));
        await Fails(409, () => book.Exit(p.Id, Close() with { RequestId = mark.RequestId }));
        await Fails(409, () => book.Run((s, _) => s.AdjustAsync(book.Owner, book.Id, new(1, mark.RequestId, "collision"), default)));
        await book.Run(async (_, db) =>
        {
            Assert.Equal(1, await db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == book.Id));
            Assert.Equal(2, await db.Set<PortfolioCashEntry>().CountAsync(f => f.PortfolioId == book.Id));
            Assert.Equal(2, await db.Set<PortfolioPositionMark>().CountAsync(f => f.PortfolioId == book.Id));
            Assert.Equal(2, await db.Set<PortfolioActivity>().CountAsync(f => f.PortfolioId == book.Id && f.Kind == "simulated_mark"));
            return true;
        });
        await book.Exit(p.Id, Close());
        await Fails(409, () => book.Mark(p.Id, Close()));
        book.Advance();
        Assert.Equal(receipts[0], await book.Mark(p.Id, mark));
        Assert.Equal(zero, await book.Mark(p.Id, Close(0m) with { RequestId = zero.RequestId, ObservedAt = zero.ObservedAt }));
    }

    [PortfolioSqlFact]
    public async Task ShortCoverAtTwiceEntryRecordsZeroSettlementWithReplayableReceipt()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, false, true, true, true));
        var opened = await book.Enter(Open() with { Direction = "short" }); // 2 × 100 at 3.75; reserve 750
        var cover = Close(7.5m);
        var settled = await book.Exit(opened.PositionId, cover);
        Assert.Equal(-750m, settled.RealizedPnl);
        Assert.Equal(0m, settled.CashDelta);
        book.Advance();
        Assert.Equal(settled, await book.Exit(opened.PositionId, cover));
        await Fails(409, () => book.Exit(opened.PositionId, cover with { Price = 8m }));
        Assert.Equal(450m, (await book.Summary()).Cash);
        await book.Run(async (_, db) =>
        {
            var ledger = await db.Set<PortfolioCashEntry>().SingleAsync(x => x.PortfolioId == book.Id && x.RequestId == cover.RequestId);
            Assert.Equal("simulated_close", ledger.Kind);
            Assert.Equal(0m, ledger.Amount);
            var fill = await db.Set<PortfolioFill>().SingleAsync(x => x.PortfolioId == book.Id && x.RequestId == cover.RequestId);
            Assert.Equal("buy", fill.Side);
            Assert.Equal(7.5m, fill.Price);
            return true;
        });
    }

    [PortfolioSqlFact]
    public async Task OnlyAnExplicitZeroCloseOfAnOptionCanRecordWorthlessExpiry()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, false, true, true, true, true));
        foreach (var instrument in new[] { "stock", "future" })
        {
            var other = await book.Enter(Open() with { InstrumentType = instrument, ContractMultiplier = 1 });
            await Fails(400, () => book.Exit(other.PositionId, Close(0m)));
            await Fails(400, () => book.Mark(other.PositionId, Close(0m)));
        }
        var longOption = await book.Enter(Open());
        var expiry = Close(0m);
        var loss = await book.Exit(longOption.PositionId, expiry);
        Assert.Equal(0m, loss.CashDelta);
        Assert.Equal(-750m, loss.RealizedPnl);
        Assert.Equal(loss, await book.Exit(longOption.PositionId, expiry));
        var shortOption = await book.Enter(Open() with { Quantity = 1, Direction = "short" });
        var cover = await book.Exit(shortOption.PositionId, Close(0m));
        Assert.Equal(750m, cover.CashDelta);
        Assert.Equal(375m, cover.RealizedPnl);
        Assert.Equal(2, await book.Run((_, db) => db.Set<PortfolioFill>().CountAsync(f => f.PortfolioId == book.Id && f.Price == 0m)));
    }

    [PortfolioSqlFact]
    public async Task SwingEngineCannotSeeMatchMarkOrCloseAgentLotsAndVoidRefundsCollateralOnce()
    {
        var book = new Book();
        await book.Init();
        await book.Grant(new(false, true, true, true, true));
        var agent = await book.Enter(Open("ABC") with { InstrumentType = "stock", Direction = "short", Quantity = 5, ContractMultiplier = 1, Price = 10m });
        var legacy = Guid.NewGuid();
        await book.Run(async (_, db) =>
        {
            // Legacy writer, identical ticker, no new columns. DACPAC must supply Swing/stock/long/1.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT portfolio.Positions (Id,PortfolioId,Ticker,Quantity,Entry,InitialStop,CurrentStop,Status,OpenedAt,EntryCost)
                VALUES ({legacy},{book.Id},N'ABC',1,10,9,9,N'open',{Now},10.01);
                """);
            db.Add(new PortfolioCashEntry(Guid.NewGuid(), book.Id, Guid.NewGuid(), "entry", -10.01m, Now, "ABC"));
            var day = DateOnly.FromDateTime(Now.UtcDateTime);
            if (await db.Set<PortfolioExchangeSession>().FindAsync("india", day) is null)
                db.Add(new PortfolioExchangeSession("india", day, Now.AddMinutes(-45), Now.AddHours(5.5), "fixture", Now.AddDays(-1)));
            return await db.SaveChangesAsync();
        });
        Assert.Equal(2, (await book.Read()).Positions.Count);
        await Fails(409, () => book.Run((s, _) => s.RequestCloseAsync(book.Owner, book.Id, agent.PositionId, Guid.NewGuid(), default)));
        var swingPending = await book.Run((s, _) => s.RequestCloseAsync(book.Owner, book.Id, legacy, Guid.NewGuid(), default));
        var summary = await book.Summary();
        Assert.Equal(1.019m, summary.TotalOpenRiskAmount);
        Assert.Equal(50m, summary.AgentReservedCapital);
        var state = await book.Run((s, _) => s.AgentStateAsync(book.Agent, book.Id, default));
        Assert.Equal(swingPending.Id, Assert.Single(JsonSerializer.SerializeToElement(state).GetProperty("Commands")
            .EnumerateArray()).GetProperty("Id").GetGuid());
        var p = Assert.Single(JsonSerializer.SerializeToElement(state).GetProperty("Positions").EnumerateArray());
        Assert.Equal(legacy, p.GetProperty("Id").GetGuid());
        Assert.Equal("swing", p.GetProperty("Origin").GetString());
        Assert.Equal(1, p.GetProperty("ContractMultiplier").GetInt32());
        await Fails(404, () => book.Exit(legacy, Close()));
        var rev = (await book.Summary()).Revision;
        await book.Run((s, db) => s.ExecuteTickAsync(book.Agent, book.Id,
            new(Guid.NewGuid(), rev, "intraday", [new("ABC", 8, Now, "zerodha")], null, Now), false, new SwingPortfolioContextService(db), default));
        var untouched = Assert.Single((await book.Read()).Positions);
        Assert.Equal(agent.PositionId, untouched.Id);
        Assert.Equal("simulated", untouched.Source);
        Assert.Equal(10m, untouched.LastPrice);
        var cash = (await book.Summary()).Cash;
        for (var i = 0; i < 2; i++)
            await book.Run(async (s, _) => { await s.VoidAsync(book.Owner, book.Id, agent.PositionId, default); return true; });
        Assert.Equal(cash + 50m, (await book.Summary()).Cash);
        await Fails(409, () => book.Exit(agent.PositionId, Close()));
    }

    [Fact]
    public void AgentEndpointsRequireExecutionApplicationRoleAndWirePriceRequiresExplicitOffset()
    {
        Assert.Equal(PortfolioIdentity.Execution, typeof(PortfolioAgentController).GetMethod("PositionAction")!
            .GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        static ClaimsPrincipal Caller(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));
        var role = new Claim("roles", "Portfolio.Execute");
        Assert.True(PortfolioIdentity.HasAppRole(Caller(role), PortfolioIdentity.Execution));
        Assert.False(PortfolioIdentity.HasAppRole(Caller(role, new Claim("scp", "access_as_user")), PortfolioIdentity.Execution));
        Assert.False(PortfolioIdentity.HasAppRole(Caller(role, new Claim("idtyp", "user")), PortfolioIdentity.Execution));
        Assert.False(PortfolioIdentity.HasAppRole(Caller(new Claim("roles", "Portfolio.Plan")), PortfolioIdentity.Execution));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CloseSimulatedPositionRequest>("""{"ObservedAt":"2026-03-04T15:00:00"}"""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CloseSimulatedPositionRequest>("""{"ObservedAt":"2026-03-04T15:00:00Z"}"""));
    }
}
