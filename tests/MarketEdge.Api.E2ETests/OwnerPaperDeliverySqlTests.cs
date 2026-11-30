using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketEdge.Api.E2ETests;

public sealed class OwnerPaperDeliverySqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Web);

    [OwnerPaperDeliveryFact]
    public async Task PreparedAndAddedWatchlistAndScheduledPaperFillReachTheVerifiedTopicOnce()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        await fixture.SeedAsync("CUPID", "MANKIND");
        await fixture.CertifyAsync();
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var planner = owner with { PrincipalId = Guid.NewGuid() };
        var executor = owner with { PrincipalId = Guid.NewGuid() };
        var target = SwingPortfolioPaperFlowFixture.Target;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        await using var db = fixture.Open();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        var service = new PortfolioService(db, fixture.Clock);
        var evidence = new SwingPortfolioContextService(db);
        var id = (await service.CreateAsync(owner, new("Owner acceptance fixture", "india", 1000m, null, "fixture"), ct)).Id;
        db.AddRange(new PortfolioGrant(id, planner.PrincipalId, true, false), new PortfolioGrant(id, executor.PrincipalId, false, true));
        await db.SaveChangesAsync(ct);
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, owner, id);

        PortfolioPick Pick(JsonElement context, string ticker, decimal trigger, decimal maxEntry)
        {
            var candidate = Assert.Single(context.GetProperty("candidates").EnumerateArray(),
                candidate => candidate.GetProperty("ticker").GetString() == ticker);
            var stop = Assert.Single(candidate.GetProperty("confirmedSwingLows").EnumerateObject());
            return new(ticker, 80, $"Synthetic {ticker} setup.", trigger, maxEntry, stop.Name, 10,
                new($"Synthetic {ticker} base.", $"Break {trigger}.", "Break the confirmed swing low.", "Bounded risk."));
        }

        // Deterministic owner/planner calls at the native tool's service boundary; no model or external identity.
        await service.ReconcilePlanningWatchlistAsync(planner, id, ct);
        var initialScreen = Json(await service.PlanningScreenAsync(planner, id, evidence, ct));
        var initialSnapshot = initialScreen.GetProperty("snapshotId").GetString()!;
        await service.ReserveWatchlistBudgetAsync(planner, id, new(initialSnapshot, target), evidence, ct);
        string[] initialFinalists = ["CUPID"];
        var context = Json(await service.PlanningFinalistsAsync(planner, id, new(initialSnapshot, initialFinalists), evidence, ct));
        var selection = new PlanningFinalistSelectionRequest(initialSnapshot, initialFinalists,
            new(initialSnapshot, id, target, [Pick(context, "CUPID", 105, 107)]));
        var prepared = await service.SubmitFinalistsAsync(planner, id, selection, evidence, ct);
        Assert.True(prepared.Created);
        Assert.Equal(["CUPID"], prepared.Tickers);
        var accepted = Json(await service.PlanningScreenAsync(planner, id, evidence, ct)).GetProperty("acceptedPlan");
        Assert.False(accepted.GetProperty("created").GetBoolean());
        Assert.Equal(prepared.PlanId, accepted.GetProperty("planId").GetGuid());
        var cupid = await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(w => w.PortfolioId == id, ct);
        var cupidThesis = await db.Set<SwingEntryThesis>().AsNoTracking().SingleAsync(t => t.WatchItemId == cupid.Id, ct);
        fixture.Clock.Now += TimeSpan.FromSeconds(1); // Distinguish publication and addition in the outbox's FIFO order.
        // The prior prepare used the session budget; grant a one-use permit only in this test database.
        db.Add(new WatchlistPreviewTestTicket(Guid.NewGuid(), id, target, prepared.PlanId, 1, fixture.Clock.Now, owner.PrincipalId));
        await db.SaveChangesAsync(ct);
        var screen = Json(await service.PreviewScreenAsync(planner, id, evidence, ct));
        Assert.Equal(prepared.PlanId, screen.GetProperty("acceptedPlanId").GetGuid());
        Assert.Equal(["MANKIND"], screen.GetProperty("candidates").EnumerateArray()
            .Select(c => c.GetProperty("ticker").GetString()));
        var snapshot = screen.GetProperty("snapshotId").GetString()!;
        await service.ReservePreviewBudgetAsync(planner, id, new(snapshot, target), evidence, ct);
        string[] finalists = ["MANKIND"];
        var chart = Json(await service.PreviewFinalistsAsync(planner, id, new(snapshot, finalists), evidence, ct));
        var request = new PlanningFinalistSelectionRequest(snapshot, finalists,
            new(snapshot, id, target, [Pick(chart, "MANKIND", 100, 102)]));
        var proposal = await service.SaveWatchlistPreviewAsync(planner, id, request, evidence, ct);
        Assert.False(proposal.Published);
        Assert.Equal(finalists, proposal.Tickers);
        Assert.Equal(proposal.ProposalId, (await service.SaveWatchlistPreviewAsync(planner, id, request, evidence, ct)).ProposalId);
        Assert.Single(await db.Set<PortfolioWatchItem>().AsNoTracking().Where(w => w.PortfolioId == id).ToListAsync(ct));
        Assert.Equal(1, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == id, ct));
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(f => f.PortfolioId == id, ct));

        var approval = new ApproveWatchPicks(finalists);
        var promotion = await service.ApproveWatchlistPreviewAsync(planner, id, proposal.ProposalId, approval, evidence, ct);
        Assert.Equal(finalists, promotion.Added);
        Assert.Equal(["CUPID"], promotion.AlreadyWaiting);
        Assert.Equal(["CUPID", "MANKIND"], promotion.ResultingWatchlist);
        Assert.Equal(Json(promotion).GetRawText(),
            Json(await service.ApproveWatchlistPreviewAsync(planner, id, proposal.ProposalId, approval, evidence, ct)).GetRawText());
        Assert.Equal(Json(cupid).GetRawText(), Json(await db.Set<PortfolioWatchItem>().AsNoTracking().SingleAsync(w => w.Id == cupid.Id, ct)).GetRawText());
        Assert.Equal(cupidThesis, await db.Set<SwingEntryThesis>().AsNoTracking().SingleAsync(t => t.WatchItemId == cupid.Id, ct));
        Assert.Single(await db.Set<PortfolioWatchItem>().AsNoTracking().Where(w => w.PortfolioId == id && w.Ticker == "MANKIND").ToListAsync(ct));
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(f => f.PortfolioId == id, ct));
        Assert.Equal(2, await db.Set<TelegramDelivery>().CountAsync(d => d.PortfolioId == id, ct));

        await service.SetSwingScheduleAsync(owner, id, new(true, 60, 0), ct);
        Assert.Null((await service.ClaimSwingJobAsync(executor, id, "execute", new("india"), ct)).Job);
        fixture.Clock.Now = SwingPortfolioPaperFlowFixture.Morning;
        var job = (await service.ClaimSwingJobAsync(executor, id, "execute", new("india"), ct)).Job;
        Assert.NotNull(job);
        Assert.Equal(target, job.Window.Session);
        Assert.Equal("morning", job.Window.Slot);
        Assert.Null((await service.ClaimSwingJobAsync(executor, id, "execute", new("india"), ct)).Job);
        var tick = new PortfolioTickRequest(job.JobId, promotion.Revision, job.Window.Slot,
            [new("CUPID", 101, job.Window.DueAt, "zerodha"), new("MANKIND", 101, job.Window.DueAt, "zerodha")],
            null, job.Window.DueAt);
        var scheduledExecutor = executor with { ScheduleJobId = job.JobId };
        var run = Assert.IsType<SwingRunResult>(await service.ExecuteTickAsync(scheduledExecutor, id, tick, false, evidence, ct));
        Assert.Equal("processed", run.Status);
        Assert.Contains(run.Actions, a => a.Kind == "entry" && a.Ticker == "MANKIND");
        var replay = Assert.IsType<SwingRunResult>(await service.ExecuteTickAsync(scheduledExecutor, id, tick, false, evidence, ct));
        Assert.Equal("already_processed", replay.Status);
        Assert.Equal(run.RunId, replay.RunId);
        await service.FinishSwingJobAsync(executor, id, "execute", new(job.JobId, "succeeded", null), ct);
        Assert.Null((await service.ClaimSwingJobAsync(executor, id, "execute", new("india"), ct)).Job);
        Assert.Equal(run.RunId, (await db.Set<PortfolioFill>().AsNoTracking().SingleAsync(f => f.PortfolioId == id, ct)).RequestId);
        Assert.Equal("active", await db.Set<PortfolioWatchItem>().Where(w => w.Id == cupid.Id).Select(w => w.Status).SingleAsync(ct));
        Assert.Equal("succeeded", (await service.GetSwingScheduleAsync(executor, id, "execute", ct)).Last?.Status);

        var receipts = await db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == id).ToArrayAsync(ct);
        Assert.Equal(3, receipts.Length);
        Assert.Contains(receipts, d => d.Kind == "plan" && d.ReceiptId == prepared.PlanId);
        Assert.Contains(receipts, d => d.Kind == "addition" && d.ReceiptId == promotion.ReceiptId);
        Assert.Contains(receipts, d => d.Kind == "swing" && d.ReceiptId == run.RunId);

        var listener = Guid.NewGuid();
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.TenantId == owner.TenantId && b.OwnerId == owner.PrincipalId, ct);
        bot.ListenerId = listener;
        bot.HeartbeatAt = fixture.Clock.Now;
        await db.SaveChangesAsync(ct);
        var messages = await DeliverAsync(fixture, owner, planner, id, listener, bot.BotUserId, ct);
        Assert.Equal(3, messages.GetArrayLength());
        var route = await db.Set<TelegramPortfolioTopic>().AsNoTracking().SingleAsync(r => r.PortfolioId == id, ct);
        Assert.Equal(17, route.MessageThreadId);
        foreach (var message in messages.EnumerateArray())
        {
            Assert.Equal(route.ChatId, message.GetProperty("chat_id").GetInt64());
            Assert.Equal(route.MessageThreadId, message.GetProperty("message_thread_id").GetInt32());
        }
        Assert.Equal("[India Swing] Published watchlist for 2024-01-05. Added: CUPID. Retained: 0.", messages[0].GetProperty("text").GetString());
        Assert.Equal("[India Swing] Approved watchlist addition. Added: MANKIND. Other waiting setups retained.", messages[1].GetProperty("text").GetString());
        var paperMessage = messages[2].GetProperty("text").GetString()!;
        Assert.StartsWith("[India Swing]\n\nPaper Swing run\nSession: 2024-01-05", paperMessage);
        Assert.Contains("Entries (1)\n\nMANKIND", paperMessage);
        Assert.Contains("Current positions after run (1)", paperMessage);
        Assert.Contains(messages[2].GetProperty("entities").EnumerateArray(), e =>
            e.GetProperty("type").GetString() == "bold" && e.GetProperty("offset").GetInt32() == 0);
        Assert.Contains("Total defined open risk:", paperMessage);
        Assert.All(await db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == id).ToArrayAsync(ct),
            d => Assert.Equal("sent", d.Status));
        Assert.Equal(0, (await service.TelegramDeliverySummaryAsync(owner, id, ct)).Pending);
    }

    private static async Task<JsonElement> DeliverAsync(SwingPortfolioPaperFlowFixture fixture, PortfolioActor owner,
        PortfolioActor planner, Guid portfolioId, Guid listener, long botUserId, CancellationToken ct)
    {
        // Loopback fixture bridge for identity only. All claim/begin/ack state changes are real SQL service calls.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var cipher = new TelegramTokenCipher(new ConfigurationBuilder().Build());
        TelegramSettingsService Settings(MarketEdgeDbContext db) => new(db, fixture.Clock, cipher);
        TelegramOutboxLease Lease(MarketEdgeDbContext db, Guid listenerId, int botVersion) =>
            new(Settings(db), owner, listenerId, botVersion);
        const string transport = "/api/telegram/transport";
        app.MapPost($"{transport}/heartbeat", async (TelegramHeartbeatRequest request, CancellationToken cancel) =>
        {
            await using var db = fixture.Open();
            return await Settings(db).HeartbeatAsync(owner, request, cancel);
        });
        app.MapPost($"{transport}/outbox/claim", async (TelegramOutboxClaimRequest request, CancellationToken cancel) =>
        {
            await using var db = fixture.Open();
            var claim = await new PortfolioService(db, fixture.Clock)
                .ClaimTelegramDeliveryAsync(Lease(db, request.ListenerId, request.BotVersion), cancel);
            return claim is null ? Results.NoContent() : Results.Ok(claim);
        });
        app.MapPost(transport + "/outbox/{id:guid}/begin", async (Guid id, TelegramOutboxBeginRequest request, CancellationToken cancel) =>
        {
            await using var db = fixture.Open();
            var send = await new PortfolioService(db, fixture.Clock)
                .BeginTelegramDeliveryAsync(Lease(db, request.ListenerId, request.BotVersion), id, new(request.LeaseId), cancel);
            return send is null ? Results.NoContent() : Results.Ok(send);
        });
        app.MapPost(transport + "/outbox/{id:guid}/ack", async (Guid id, TelegramOutboxAckRequest request, CancellationToken cancel) =>
        {
            await using var db = fixture.Open();
            await new PortfolioService(db, fixture.Clock).AckTelegramDeliveryAsync(Lease(db, request.ListenerId, request.BotVersion),
                id, new(request.LeaseId, request.Outcome, request.RetryAfterSeconds), cancel);
            return Results.NoContent();
        });
        app.MapGet($"/api/portfolios/{portfolioId:D}/agent/telegram/settings", async (CancellationToken cancel) =>
        {
            await using var db = fixture.Open();
            return await Settings(db).AgentSettingsAsync(planner, portfolioId, cancel);
        });
        await app.StartAsync(ct);
        var root = Environment.GetEnvironmentVariable(OwnerPaperDeliveryFactAttribute.RepoVariable)!;
        var start = new ProcessStartInfo("python")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-IB", Path.Combine(root, "scripts", "tests", "owner_paper_delivery.py"), root,
            Assert.Single(app.Urls), portfolioId.ToString("D"), listener.ToString("D"), botUserId.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the local listener fixture.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync(ct); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        Assert.True(child.ExitCode == 0, $"Telegram listener fixture failed: {await errors}");
        return JsonSerializer.Deserialize<JsonElement>(await output);
    }
}

public sealed class OwnerPaperDeliveryFactAttribute : FactAttribute
{
    internal const string RepoVariable = "MARKETEDGE_OWNER_PAPER_DELIVERY_REPO";

    public OwnerPaperDeliveryFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(RepoVariable)) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MARKETEDGE_PORTFOLIO_TEST_DATABASE")))
            Skip = "Run scripts\\Test-LocalOwnerPaperDelivery.ps1 against a disposable local SQL database.";
    }
}
