using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.E2ETests;

// Each market/day has its own synthetic Stage 2 run, scanner hits, confirmed pivot, calendar and regime.
// Exercise the real SQL evidence reader and tick transaction; no model, feed, or broker.
public sealed class SwingRotationSqlTests
{
    [PortfolioSqlFact]
    public async Task FiveVerifiedClosesCanSwapAtASmallProfitOrLossAndReplayBothFills()
    {
        foreach (var (market, mark) in new[] { ("india", 102m), ("us", 98m) })
        {
            var day = await MarketDay.CreateAsync(market, 1);
            var run = await day.ExecuteAsync(new(Mark: mark, LowerPick: true));
            var sell = Assert.Single(run.Result.Actions, a => a.Kind == "exit");
            var buy = Assert.Single(run.Result.Actions, a => a.Kind == "entry");
            Assert.Equal(("rotation_exit", run.Nominee), (sell.Reason, sell.PositionId));
            Assert.Equal(("rotation_entry", day.Top), (buy.Reason, buy.Ticker));
            Assert.Equal(buy.PositionId, sell.RelatedPositionId);
            Assert.Equal(sell.PositionId, buy.RelatedPositionId);
            Assert.Equal("Rank one has the stronger confirmed setup.", sell.ReplacementReason);
            Assert.Equal(sell.ReplacementReason, buy.ReplacementReason);

            var replay = await day.TickAsync(run, run.Tick with { RequestId = Guid.NewGuid(), Revision = -1, Observations = [] });
            Assert.Equal(JsonSerializer.Serialize(run.Result with { Status = "already_processed" }), JsonSerializer.Serialize(replay));
            await using var db = day.Fixture.Open();
            var fills = await db.Set<PortfolioFill>().Where(f => f.PortfolioId == run.Id).ToArrayAsync();
            Assert.Equal(2, fills.Length);
            Assert.All(fills, f => Assert.Equal((run.Tick.RequestId, day.Window), (f.RequestId, f.ObservedAt)));
            var exit = Assert.Single(fills, f => f.Side == "sell");
            var entry = Assert.Single(fills, f => f.Side == "buy");
            Assert.Equal((run.Nominee, mark, 10), (exit.PositionId, exit.Price, exit.Quantity));
            Assert.Equal(exit.Quantity * mark * .001m, exit.Fee);
            var net = exit.Quantity * mark - exit.Fee - 1001m;
            Assert.Equal(net, sell.RealizedPnl);
            Assert.Equal(net, (await db.Set<PortfolioPosition>().SingleAsync(p => p.Id == run.Nominee)).RealizedPnl);
            Assert.Equal(buy.PositionId, entry.PositionId);
            var thesis = await db.Set<SwingEntryThesis>().SingleAsync(t => t.PortfolioId == run.Id && t.FilledPositionId == entry.PositionId);
            Assert.Equal((day.Top, sell.ReplacementReason), (thesis.Ticker, thesis.ReplacementReason));
            Assert.Equal(3, await db.Set<PortfolioPosition>().CountAsync(p => p.PortfolioId == run.Id && p.Status == "open"));
            Assert.Equal(1000m + mark * 10 - exit.Fee - entry.Price * entry.Quantity - entry.Fee,
                await db.Set<PortfolioCashEntry>().Where(x => x.PortfolioId == run.Id).SumAsync(x => x.Amount));
            Assert.Single(await db.Set<PortfolioTick>().Where(t => t.PortfolioId == run.Id).ToArrayAsync());
            var history = await db.Set<PortfolioActivity>().Where(a => a.PortfolioId == run.Id).ToListAsync();
            Assert.Contains(history, a => a.Kind == "rotation_exit" && a.Detail.Contains("realized net P&L")
                && a.Detail.Contains(run.Tick.RequestId.ToString()));
            Assert.Contains(history, a => a.Kind == "rotation_entry" && a.Detail.Contains("stronger confirmed setup")
                && a.Detail.Contains(run.Tick.RequestId.ToString()));
        }
    }

    [PortfolioSqlFact]
    public async Task AgeThresholdFreshnessAndProtectionNeverAuthorizeAStandaloneExit()
    {
        var day = await MarketDay.CreateAsync("us", 2);
        foreach (var (settings, reason) in new (Settings, string)[]
        {
            (new(FourCloses: true), "nominee_too_young"), // Open Tuesday, evaluated next Monday (> five elapsed days).
            (new(Mark: 105m), "nominee_not_stalled"),     // Equality at +0.5R is not stalled.
            (new(Mark: 110m), "nominee_protected"),       // This candle's +1R stop move must happen first.
            (new(OldMark: true), "missing_holding_marks"),
            (new(OldEntryMark: true), "no_fresh_entry_mark"),
            (new(EntryPrice: 99m), "below_entry_band"),
            (new(WrongPivot: true), "eligibility_changed"),
            (new(NoStage: true), "eligibility_changed"),
            (new(Removed: true), "nomination_removed"),
            (new(Changed: true), "nomination_changed"),
            (new(StaleNominee: true), "nominee_no_longer_open"),
            (new(Legacy: true), "total_capacity"),
            (new(Holdings: 4), "replacement_above_capacity"),
        })
        {
            var run = await day.ExecuteAsync(settings);
            Assert.Contains(run.Result.Actions, a => a.Reason == reason);
            Assert.DoesNotContain(run.Result.Actions, a => a.Kind is "entry" or "exit");
            await using var db = day.Fixture.Open();
            Assert.False(await db.Set<PortfolioFill>().AnyAsync(f => f.PortfolioId == run.Id));
            var held = await db.Set<PortfolioPosition>().SingleAsync(p => p.Id == run.Nominee);
            Assert.Equal("open", held.Status);
            if (settings.Mark == 110m)
            {
                Assert.Contains(run.Result.Actions, a => a.Reason == "protect_profit");
                Assert.Equal(100m, held.CurrentStop);
            }
        }
    }

    [PortfolioSqlFact]
    public async Task RankedOrdinaryEntriesTakeTheLastSlotIncludingProtectedHoldingsAndNeverRotateToUpsize()
    {
        var day = await MarketDay.CreateAsync("india", 3);
        foreach (var (settings, winner) in new (Settings, string)[]
        {
            (new(Holdings: 2, LowerPick: true, AgentPosition: true), day.Top),
            (new(Holdings: 2, LowerPick: true, TiedRanks: true, Legacy: true), day.Lower),
            (new(Holdings: 2, LowerPick: true, EntryPrice: 99m), day.Lower),
            (new(Holdings: 1, Cash: 101m), day.Top),
        })
        {
            var run = await day.ExecuteAsync(settings);
            Assert.DoesNotContain(run.Result.Actions, a => a.Kind == "exit");
            var buy = Assert.Single(run.Result.Actions, a => a.Kind == "entry");
            Assert.Equal(winner, buy.Ticker);
            if (settings.Cash == 101m) Assert.Equal(1, buy.Quantity);
            await using var db = day.Fixture.Open();
            Assert.Equal(settings.Holdings + 1,
                await db.Set<PortfolioPosition>().CountAsync(p => p.PortfolioId == run.Id && p.Origin == "swing" && p.Status == "open"));
            if (settings.AgentPosition)
                Assert.Null((await db.Set<PortfolioPosition>().SingleAsync(p => p.PortfolioId == run.Id && p.Origin == "agent")).LastPrice);
            Assert.Single(await db.Set<PortfolioFill>().Where(f => f.PortfolioId == run.Id).ToArrayAsync());
        }
    }

    [PortfolioSqlFact]
    public async Task CashBlockedEntryUsesNetProceedsAndProjectedEquityOrDoesNotSell()
    {
        var day = await MarketDay.CreateAsync("india", 4);
        var ok = await day.ExecuteAsync(new(Holdings: 1, Cash: 0m, Mark: 99m));
        Assert.Contains(ok.Result.Actions, a => a.Reason == "rotation_exit");
        // Net equity after exit fee is 989.01, 2% risk buys 3 whole shares (5.195 per share).
        Assert.Contains(ok.Result.Actions, a => a.Reason == "rotation_entry" && a.Quantity == 3);

        foreach (var settings in new[]
        {
            // Gross sale would cover the 100.10 unit; net 100.08981 will not.
            new Settings(Holdings: 2, Units: 1, Mark: 100.19m, Cash: 0m),
            // Before exit 2% of equity (259.75) is exactly 5.195. Deducting even the small sell fee forbids a share.
            new Settings(Holdings: 2, Units: 1, Mark: 100m, Cash: 58.75m, OtherUnits: 1),
        })
        {
            var run = await day.ExecuteAsync(settings);
            Assert.Contains(run.Result.Actions, a => a.Reason == "replacement_risk_or_cash_limit");
            await using var db = day.Fixture.Open();
            Assert.False(await db.Set<PortfolioFill>().AnyAsync(f => f.PortfolioId == run.Id));
        }
    }

    [PortfolioSqlFact]
    public async Task RegimeLimitAndPendingCloseAreAppliedBeforeRankedEntries()
    {
        var caution = await MarketDay.CreateAsync("us", 5, "Caution");
        var atLimit = await caution.ExecuteAsync(new(Holdings: 1, LowerPick: true));
        Assert.Contains(atLimit.Result.Actions, a => a.Reason == "rotation_entry");
        Assert.Contains(atLimit.Result.Actions, a => a.Reason == "risk_capacity" && a.Ticker == caution.Lower);
        var above = await caution.ExecuteAsync(new(Holdings: 2, OtherAtRisk: true));
        Assert.Contains(above.Result.Actions, a => a.Reason == "replacement_above_capacity");
        Assert.DoesNotContain(above.Result.Actions, a => a.Kind is "entry" or "exit");
        var closed = await caution.ExecuteAsync(new(QueueClose: true));
        Assert.Equal("user_close", Assert.Single(closed.Result.Actions, a => a.Kind == "exit").Reason);
        Assert.Equal("rotation_not_needed", Assert.Single(closed.Result.Actions, a => a.Kind == "entry").Reason);
    }

    [PortfolioSqlFact]
    public async Task VerifiedMixedAllowsOnlyOneAtRiskEntryAndDoesNotLiquidateOtherHoldings()
    {
        foreach (var market in new[] { "india", "us" })
        {
            var day = await MarketDay.CreateAsync(market, 7, "Mixed");
            var free = await day.ExecuteAsync(new(Holdings: 0, Legacy: true, LowerPick: true));
            Assert.Equal(day.Top, Assert.Single(free.Result.Actions, a => a.Kind == "entry").Ticker);
            Assert.Contains(free.Result.Actions, a => a.Ticker == day.Lower && a.Reason == "risk_capacity");
            var occupied = await day.ExecuteAsync(new(Holdings: 2, Legacy: true, LowerPick: true));
            Assert.DoesNotContain(occupied.Result.Actions, a => a.Kind is "entry" or "exit");
            Assert.Contains(occupied.Result.Actions, a => a.Ticker == day.Top && a.Reason == "risk_capacity");
        }
    }

    [PortfolioSqlFact]
    public async Task VerifiedRiskOffClosesWinnersAndLosersWithoutAPlanAndNeverReentersOnReplay()
    {
        foreach (var market in new[] { "india", "us" })
        {
            var day = await MarketDay.CreateAsync(market, 6, "RiskOff");
            var run = await day.ExecuteAsync(new(Mark: 98m, Holdings: 3, FourCloses: true, AgentPosition: true,
                NoPlan: market == "india", LowerPick: true, QueueClose: true));
            Assert.Contains(run.Result.Actions, a => a.Kind == "skip" && a.Reason == "risk_off");
            Assert.DoesNotContain(run.Result.Actions, a => a.Kind is "entry" or "stop_move");
            var exits = run.Result.Actions.Where(a => a.Kind == "exit").ToList();
            Assert.Equal(3, exits.Count);
            Assert.All(exits, a => Assert.Equal("risk_off_exit", a.Reason));
            Assert.Equal(-21.98m, Assert.Single(exits, a => a.PositionId == run.Nominee).RealizedPnl);
            Assert.All(exits.Where(a => a.PositionId != run.Nominee), a => Assert.Equal(7.99m, a.RealizedPnl));
            var replay = await day.TickAsync(run, run.Tick with { RequestId = Guid.NewGuid(), Revision = -1, Observations = [] });
            Assert.Equal(JsonSerializer.Serialize(run.Result with { Status = "already_processed" }), JsonSerializer.Serialize(replay));
            await using var db = day.Fixture.Open();
            var survivor = await db.Set<PortfolioPosition>().SingleAsync(p => p.PortfolioId == run.Id && p.Status == "open");
            Assert.Equal("agent", survivor.Origin);
            Assert.Equal("completed", (await db.Set<PortfolioCommand>().SingleAsync(c => c.PortfolioId == run.Id)).Status);
            var sells = await db.Set<PortfolioFill>().Where(f => f.PortfolioId == run.Id).ToArrayAsync();
            Assert.Equal(3, sells.Length);
            Assert.All(sells, f => Assert.Equal("sell", f.Side));
            Assert.Equal(3, await db.Set<PortfolioCashEntry>().CountAsync(e => e.PortfolioId == run.Id && e.Kind == "exit"));
            Assert.Equal(3, await db.Set<PortfolioActivity>().CountAsync(e => e.PortfolioId == run.Id && e.Kind == "risk_off_exit"));
        }
    }

    [PortfolioSqlFact]
    public async Task RiskOffNeedsFreshMarksAndACurrentRegime()
    {
        var day = await MarketDay.CreateAsync("us", 8, "RiskOff");
        var partial = await day.ExecuteAsync(new(OldMark: true));
        Assert.Equal(2, partial.Result.Actions.Count(a => a.Kind == "exit"));
        Assert.Contains(partial.Result.Actions, a => a.Reason == "risk_off_no_fresh_mark" && a.PositionId == partial.Nominee);
        day.Fixture.Clock.Now = day.Fixture.Clock.Now.AddMinutes(5);
        var next = await day.TickAsync(partial, partial.Tick with
        {
            RequestId = Guid.NewGuid(), Revision = partial.Result.Revision, WindowStart = day.Window.AddMinutes(5),
            Observations = [new("HOLD0", 99m, day.Window.AddMinutes(5), "yahoo")]
        });
        Assert.Equal(partial.Nominee, Assert.Single(next.Actions, a => a.Reason == "risk_off_exit").PositionId);

        var stale = await MarketDay.CreateAsync("india", 9, "RiskOff", staleRegime: true);
        var held = await stale.ExecuteAsync(new(Mark: 98m));
        Assert.DoesNotContain(held.Result.Actions, a => a.Kind is "entry" or "exit");
        Assert.Contains(held.Result.Actions, a => a.Reason == "regime_blocks_entries");
        var stopped = await stale.ExecuteAsync(new(Mark: 88m));
        Assert.Equal("stop_exit", Assert.Single(stopped.Result.Actions, a => a.Kind == "exit").Reason);
    }

    private sealed record Settings(int Holdings = 3, int Units = 10, decimal Mark = 101m, decimal Cash = 1000m,
        int OtherUnits = 10, decimal EntryPrice = 100m, bool FourCloses = false, bool LowerPick = false,
        bool OldMark = false, bool OldEntryMark = false, bool WrongPivot = false, bool NoStage = false,
        bool Removed = false, bool Changed = false, bool Legacy = false, bool OtherAtRisk = false, bool QueueClose = false,
        bool StaleNominee = false, bool AgentPosition = false, bool TiedRanks = false, bool NoPlan = false);

    private sealed record Run(Guid Id, Guid Nominee, PortfolioActor Actor, PortfolioTickRequest Tick, SwingRunResult Result);

    private sealed class MarketDay(string market, int group)
    {
        public readonly SwingPortfolioPaperFlowFixture Fixture = new(sharedMemoryOnly: true);
        private readonly DateOnly _date = new DateOnly(2003, 1, 13).AddDays(14 * group); // Monday, disjoint market fixtures.
        private DateOnly Prior => _date.AddDays(-3);
        private DateTimeOffset Open(DateOnly d) => new(d, market == "india" ? new(3, 45) : new(14, 30), TimeSpan.Zero);
        public DateTimeOffset Window => Open(_date).AddMinutes(30);
        public string Top => $"ROT{group}Z";
        public string Lower => $"ROT{group}A";
        private string NoStage => $"ROT{group}N";
        private string Source => market == "india" ? "zerodha" : "yahoo";

        public static async Task<MarketDay> CreateAsync(string market, int group, string regime = "RiskOn", bool staleRegime = false)
        {
            var day = new MarketDay(market, group);
            day.Fixture.Clock.Now = day.Window.AddMinutes(1);
            await using var db = day.Fixture.Open();
            // All table identifiers below are fixed by the market, never externally supplied.
            var prefix = market == "india" ? "Indian" : "US";
            var started = day.Open(day.Prior).AddHours(7).UtcDateTime;
            await db.Database.ExecuteSqlRawAsync($$"""
                IF NOT EXISTS (SELECT 1 FROM dbo.{{prefix}}Tickers WHERE Ticker = {0})
                BEGIN
                    DECLARE @s int, @t int;
                    INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
                        VALUES ('stage2_analysis', {3}, '2003-W01', 'completed', {4}, {4});
                    SET @s = SCOPE_IDENTITY();
                    INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
                        VALUES ('scanner', {3}, '2003-W01', 'completed', {4}, {4});
                    SET @t = SCOPE_IDENTITY();
                    INSERT dbo.{{prefix}}Tickers (Ticker) VALUES ({0}), ({1}), ({2});
                    INSERT dbo.{{prefix}}StageAnalysisResults (RunId,WeekNumber,Symbol,CompanyName,SectorId,SectorName,IsStage2)
                        SELECT @s,'2003-W01',Ticker,Ticker,1,'Fixture',IIF(Ticker = {2}, 0, 1)
                        FROM dbo.{{prefix}}Tickers WHERE Ticker IN ({0},{1},{2});
                    INSERT dbo.{{prefix}}TechnicalScannerResults (RunId,ScannerName,ScanDate,Symbol,CreatedAt)
                        SELECT @t,{5},{6},Ticker,{4} FROM dbo.{{prefix}}Tickers WHERE Ticker IN ({0},{1},{2});
                    INSERT dbo.{{prefix}}Bars1D (Ticker,BarDate,[Open],High,Low,[Close],Volume)
                        SELECT Ticker,DATEADD(day,-i,{6}),100,102,IIF(i=2,95,98),100,10000
                        FROM dbo.{{prefix}}Tickers CROSS JOIN (VALUES(0),(1),(2),(3),(4)) AS d(i)
                        WHERE Ticker IN ({0},{1},{2});
                END
                """, day.Top, day.Lower, day.NoStage, market, started, market == "india" ? "NSE_SETUP" : "US_SETUP",
                day.Prior.ToDateTime(TimeOnly.MinValue));
            if (!await db.Set<PortfolioExchangeSession>().AnyAsync(s => s.Date == day._date && s.Market == market))
            {
                foreach (var offset in new[] { -7, -6, -5, -4, -3, 0 })
                {
                    var date = day._date.AddDays(offset);
                    db.Add(new PortfolioExchangeSession(market, date, day.Open(date), day.Open(date).AddHours(6.25),
                        "Rotation SQL fixture", day.Open(day._date.AddDays(-10))));
                }
                RegimeSnapshotBase regimeRow = market == "india" ? new IndianRegimeSnapshot() : new USRegimeSnapshot();
                regimeRow.AsOfDate = day.Prior;
                regimeRow.ConditionAsOfDate = day.Prior;
                regimeRow.BreadthAsOfDate = staleRegime ? day.Prior.AddDays(-1) : day.Prior;
                regimeRow.Regime = regime;
                regimeRow.RegimeLabel = regimeRow.ConditionLabel = regimeRow.BreadthLabel = "Fixture";
                regimeRow.RegimeTone = regimeRow.ConditionTone = regimeRow.BreadthTone = "neutral";
                regimeRow.Available = regimeRow.ConditionAvailable = regimeRow.BreadthAvailable = true;
                regimeRow.CreatedAt = started;
                db.Add(regimeRow);
                await db.SaveChangesAsync();
            }
            return day;
        }

        public async Task<Run> ExecuteAsync(Settings settings)
        {
            var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
            var agent = owner with { PrincipalId = Guid.NewGuid() };
            await using var db = Fixture.Open();
            var totalUnits = settings.Units + settings.OtherUnits * (settings.Holdings - 1);
            var openingCash = settings.Cash + totalUnits * 100.1m + (settings.AgentPosition ? 100m : 0m);
            var account = await new PortfolioService(db, Fixture.Clock).CreateAsync(owner,
                new("Rotation test", market, openingCash, "Fixture instructions", "model"), default);
            var id = account.Id;
            db.Add(new PortfolioGrant(id, agent.PrincipalId, false, true));
            var quotes = new List<PortfolioObservedPrice>();
            var nominee = Guid.NewGuid();
            for (var i = 0; i < settings.Holdings; ++i)
            {
                var p = new PortfolioPosition
                {
                    Id = i == 0 ? nominee : Guid.NewGuid(), PortfolioId = id, Ticker = $"HOLD{i}",
                    Quantity = i == 0 ? settings.Units : settings.OtherUnits, Entry = 100m, InitialStop = 90m,
                    CurrentStop = i == 0 || settings.OtherAtRisk ? 90m : 100m,
                    OpenedAt = Open(_date.AddDays(settings.FourCloses ? -6 : -7)).AddMinutes(15)
                };
                p.EntryCost = p.Quantity * 100.1m;
                db.Add(p);
                db.Add(new PortfolioCashEntry(Guid.NewGuid(), id, Guid.NewGuid(), "entry", -p.EntryCost, p.OpenedAt, p.Ticker));
                quotes.Add(new(p.Ticker, i == 0 ? settings.Mark : 101m,
                    i == 0 && settings.OldMark ? Window.AddMinutes(-5) : Window, Source));
            }
            if (settings.AgentPosition)
            {
                db.Add(new PortfolioPosition { Id = Guid.NewGuid(), PortfolioId = id, Ticker = "GENERIC", Origin = "agent",
                    Entry = 100m, EntryCost = 100m, Quantity = 1, OpenedAt = Open(_date) });
                db.Add(new PortfolioCashEntry(Guid.NewGuid(), id, Guid.NewGuid(), "entry", -100m, Open(_date), "GENERIC"));
            }
            var nominationId = nominee;
            if (settings.StaleNominee)
            {
                nominationId = Guid.NewGuid();
                // Same symbol was closed and subsequently reopened. Never follow the symbol to its new position.
                db.Add(new PortfolioPosition { Id = nominationId, PortfolioId = id, Ticker = "HOLD0", Status = "closed",
                    Entry = 100m, EntryCost = 100.1m, Quantity = 1, CurrentStop = 90m, InitialStop = 90m,
                    OpenedAt = Open(_date.AddDays(-14)), ClosedAt = Open(_date.AddDays(-10)) });
            }
            if (settings.QueueClose) db.Add(new PortfolioCommand
            {
                Id = Guid.NewGuid(), PortfolioId = id, RequestId = Guid.NewGuid(), PositionId = nominee, At = Open(_date)
            });
            var plan = new PortfolioPlan
            {
                Id = Guid.NewGuid(), PortfolioId = id, TargetSession = _date, AsOfSession = Prior,
                SnapshotId = "rotation fixture", SourceDigest = "rotation fixture", ProfileVersion = 1,
                At = Open(_date).AddHours(-1), Active = !settings.NoPlan
            };
            db.Add(plan);
            var topTicker = settings.NoStage ? NoStage : Top;
            foreach (var (ticker, rank) in settings.LowerPick ? new[] { (Lower, settings.TiedRanks ? 1 : 2), (topTicker, 1) } : [(topTicker, 1)])
            {
                var item = new PortfolioWatchItem
                {
                    Id = Guid.NewGuid(), PortfolioId = id, PlanId = plan.Id, Ticker = ticker, Rank = rank, Confidence = 80m,
                    FirstSession = _date, LastSession = _date, Status = settings.Removed && rank == 1 ? "removed" : "active",
                    Trigger = 100m, MaxEntry = settings.Changed ? 103m : 102m, Stop = 95m, MaxQuantity = 100,
                    Reason = "Fixture pick", SetupKey = "fixture"
                };
                var stopId = FormattableString.Invariant($"swing-low/v1:{Prior.AddDays(-2):yyyy-MM-dd}:{Prior:yyyy-MM-dd}");
                db.Add(item);
                db.Add(new PortfolioPlanSelection(id, plan.Id, ticker, rank, 80m, item.Reason,
                    settings.WrongPivot ? "obsolete-pivot-at-the-same-price" : stopId, 95m, 100m, 102m, 100));
                if (!settings.Legacy) db.Add(new SwingEntryThesis(id, plan.Id, ticker, item.Id, "Setup", "Confirmation",
                    "Invalidation", "Priority", rank == 1 ? nominationId : null, rank == 1 ? "Rank one has the stronger confirmed setup." : null));
                quotes.Add(new(ticker, rank == 1 ? settings.EntryPrice : 100m,
                    rank == 1 && settings.OldEntryMark ? Window.AddMinutes(-5) : Window, Source));
            }
            await db.SaveChangesAsync();
            var tick = new PortfolioTickRequest(Guid.NewGuid(), account.Revision, "intraday", quotes, null, Window);
            var result = await TickAsync(agent, id, tick);
            return new(id, nominee, agent, tick, result);
        }

        public Task<SwingRunResult> TickAsync(Run run, PortfolioTickRequest tick) => TickAsync(run.Actor, run.Id, tick);

        private async Task<SwingRunResult> TickAsync(PortfolioActor agent, Guid id, PortfolioTickRequest tick)
        {
            await using var db = Fixture.Open();
            return (SwingRunResult)await new PortfolioService(db, Fixture.Clock).ExecuteTickAsync(agent, id,
                tick, market == "us", new SwingPortfolioContextService(db), default);
        }
    }
}
