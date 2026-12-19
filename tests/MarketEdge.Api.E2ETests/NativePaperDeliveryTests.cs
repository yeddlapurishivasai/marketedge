using System.Security.Claims;
using System.Security.Cryptography;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class NativePaperDeliveryTests
{
    internal static IConfiguration Configuration(PortfolioActor owner, PortfolioActor chat, Guid id, string market) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Portfolios:Enabled"] = "true",
            ["Portfolios:Telegram:TokenKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Portfolios:AzureSwing:TenantId"] = owner.TenantId.ToString(),
            ["Portfolios:AzureSwing:OwnerId"] = owner.PrincipalId.ToString(),
            [$"Portfolios:AzureSwing:{market}"] = id.ToString(),
            ["Portfolios:AzureSwing:ChatPlanner"] = chat.PrincipalId.ToString(),
            ["Portfolios:AzureSwing:Planner"] = Guid.NewGuid().ToString(),
            ["Portfolios:AzureSwing:Executor"] = Guid.NewGuid().ToString()
        }).Build();

    internal sealed class Sender : ITelegramTopicTestSender
    {
        internal List<(long Chat, int Thread, string Text)> Messages { get; } = [];
        internal List<TelegramFormattedMessage> Formatted { get; } = [];
        internal bool Fail { get; set; }
        public Task TestAsync(string token, long chat, int thread, CancellationToken ct) => throw new InvalidOperationException();
        public Task SendPrivateAsync(string token, long chat, string text, CancellationToken ct) => throw new InvalidOperationException();
        public Task SendWatchlistAsync(string token, long chat, int thread, string text, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Messages.Add((chat, thread, text));
            if (Fail) throw new PortfolioError(502, "Fixture ambiguous delivery.");
            return Task.CompletedTask;
        }
        public Task SendFormattedAsync(string token, long chat, int thread, TelegramFormattedMessage message, CancellationToken ct)
        {
            Formatted.Add(message);
            return SendWatchlistAsync(token, chat, thread, message.Text, ct);
        }
    }

    private sealed class NoQuotes : IManualYahooCandle, IKiteSwingCandleClient
    {
        public Task<decimal?> ReadAsync(string market, string ticker, DateTimeOffset end, CancellationToken ct) =>
            throw new InvalidOperationException("An empty book must not fetch quotes.");
        public Task<decimal?> ReadCloseAsync(string key, string token, string symbol, DateTimeOffset end, CancellationToken ct) =>
            throw new InvalidOperationException("An empty book must not fetch quotes.");
    }

    [PortfolioSqlFact]
    public async Task NativeControllerDeliversNoActionReceiptsForBothMarketsWithoutAListenerOrDuplicateSend()
    {
        foreach (var market in new[] { "india", "us" })
            await Exercise(market, "sent");
    }

    [PortfolioSqlFact]
    public async Task UnconfirmedDeliveryDoesNotUndoOrReplayThePaperRun() => await Exercise("us", "uncertain");

    [PortfolioSqlFact]
    public async Task DisabledNotificationsRemainDisabled() => await Exercise("us", "disabled");

    [PortfolioSqlFact]
    public async Task ChangedBindingCancelsTheQueuedSnapshotInsteadOfSendingItToAnotherTopic() =>
        await Exercise("us", "canceled");

    [PortfolioSqlFact]
    public async Task ActiveTransportClaimIsNotStolenByNativeDelivery() => await Exercise("us", "claimed");

    [PortfolioSqlFact]
    public async Task ExpiredSendClearanceIsUncertainAndNeverResent() => await Exercise("us", "expired_sending");

    [PortfolioSqlFact]
    public async Task NativeDeliveryHonorsTransportRetryBackoff() => await Exercise("us", "backoff");

    private static async Task Exercise(string market, string expected)
    {
        var f = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var chat = owner with { PrincipalId = Guid.NewGuid() };
        await using var db = f.Open();
        var id = (await new PortfolioService(db, f.Clock).CreateAsync(owner,
            new("Native delivery fixture", market, 1000, null, "fixture"), default)).Id;
        var config = Configuration(owner, chat, id, market);
        var cipher = new TelegramTokenCipher(config);
        await TelegramOutboxSqlTests.EnableTestTopicAsync(db, owner, id);
        var bot = await db.Set<TelegramOwnerBot>().SingleAsync(b => b.OwnerId == owner.PrincipalId);
        bot.Ciphertext = cipher.Protect(bot, $"{bot.BotUserId}:{new string('F', 35)}");
        var topic = await db.Set<TelegramPortfolioTopic>().SingleAsync(t => t.PortfolioId == id);
        if (expected == "disabled") topic.NotifyTrades = false;
        var day = new DateOnly(2030, 3, 4).AddDays(7 * (expected switch {
            "sent" => 0, "uncertain" => 1, "disabled" => 2, "canceled" => 3, "claimed" => 4,
            "expired_sending" => 5, "backoff" => 6,
            _ => throw new InvalidOperationException("Unknown fixture outcome.")
        }));
        var open = new DateTimeOffset(day.ToDateTime(new TimeOnly(market == "india" ? 3 : 14, market == "india" ? 45 : 30)), TimeSpan.Zero);
        db.Add(new PortfolioExchangeSession(market, day, open, open.AddHours(6), "fixture", open.AddDays(-1)));
        await db.SaveChangesAsync();
        f.Clock.Now = open.AddMinutes(30);
        var service = new PortfolioService(db, f.Clock, config);
        var schedule = await service.SetSwingScheduleAsync(owner, id, new(true, 60, 0), default);
        var telegram = new TelegramSettingsService(db, f.Clock, cipher);
        var sender = new Sender { Fail = expected == "uncertain" };
        var source = new SwingPortfolioContextService(db);
        var quotes = new NoQuotes();
        var candles = new BrokerCandles(new BrokerSessions(db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), f.Clock), quotes, null!);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
            new Claim("tid", chat.TenantId.ToString()), new Claim("oid", chat.PrincipalId.ToString()),
            new Claim("idtyp", "app"), new Claim("roles", "Portfolio.Plan")
        }, "fixture")) };
        http.Request.Headers["X-MarketEdge-Native-Schedule-Version"] = schedule.Version.ToString();
        var controller = new PortfolioAgentController(service, source, config, new AuthOptions { Enabled = true }) {
            ControllerContext = new ControllerContext {
                HttpContext = http, ActionDescriptor = new ControllerActionDescriptor { ActionName = "ManualPaperRun" }
            }
        };
        async Task<SwingRunResult> Run() => Assert.IsType<SwingRunResult>(await controller.ManualPaperRun(id,
            candles, quotes, telegram, sender, default));
        var queuedFirst = expected is "canceled" or "claimed" or "expired_sending" or "backoff";
        if (queuedFirst)
        {
            var queued = Assert.IsType<SwingRunResult>(await service.RunManualPaperAsync(
                chat with { NativeScheduleVersion = schedule.Version }, id, candles, quotes, source, default));
            if (expected == "canceled")
            {
                topic.RouteVersion++;
                topic.MessageThreadId++;
            }
            else
            {
                var d = await db.Set<TelegramDelivery>().SingleAsync(d => d.Id == queued.Telegram!.DeliveryIds[0]);
                d.Status = expected switch { "expired_sending" => "sending", "backoff" => "pending", _ => "claimed" };
                if (expected == "backoff")
                {
                    d.Attempts = 1;
                    d.AvailableAt = f.Clock.Now.AddMinutes(1);
                }
                else
                {
                    d.LeaseId = Guid.NewGuid();
                    d.LeaseUntil = f.Clock.Now.AddMinutes(expected == "expired_sending" ? -1 : 2);
                }
            }
            await db.SaveChangesAsync();
        }
        var status = expected switch { "expired_sending" => "uncertain", "backoff" => "pending", _ => expected };
        var first = await Run();
        Assert.Equal(queuedFirst ? "already_processed" : "processed", first.Status);
        Assert.Equal(status, first.Telegram!.Status);
        Assert.Equal(expected == "sent", first.Telegram.Sent);
        var replay = await Run();
        Assert.Equal("already_processed", replay.Status);
        Assert.Equal(first.RunId, replay.RunId);
        Assert.Equal(status, replay.Telegram!.Status);
        Assert.Equal(expected is "sent" or "uncertain" ? 1 : 0, sender.Messages.Count);
        if (expected == "sent")
        {
            var message = Assert.Single(sender.Messages);
            Assert.Equal((bot.GroupId!.Value, 17), (message.Chat, message.Thread));
            Assert.Contains($"[{(market == "india" ? "India" : "US")} Swing]", message.Text);
            Assert.Contains(first.RunId.ToString("D"), message.Text);
            Assert.Contains("Entries (0)\nNone.", message.Text);
            Assert.Contains("Current positions after run (0)\nNone.", message.Text);
            Assert.Contains(Assert.Single(sender.Formatted).Entities, e =>
                e.Type == "bold" && message.Text.Substring(e.Offset, e.Length) == "Paper Swing run");
        }
        var deliveries = await db.Set<TelegramDelivery>().AsNoTracking().Where(d => d.PortfolioId == id).ToArrayAsync();
        Assert.Equal(expected == "disabled" ? 0 : 1, deliveries.Length);
        Assert.All(deliveries, d => Assert.Equal(status, d.Status));
        Assert.Equal(1, await db.Set<PortfolioTick>().CountAsync(t => t.PortfolioId == id));
        Assert.False(await db.Set<PortfolioFill>().AnyAsync(t => t.PortfolioId == id));
        Assert.Null((await db.Set<TelegramOwnerBot>().AsNoTracking().SingleAsync(b => b.OwnerId == owner.PrincipalId)).ListenerId);
    }
}
