using System.Security.Claims;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Moq;

namespace MarketEdge.Api.UnitTests.Services;

public sealed class PortfolioCatalogTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly MarketEdgeDbContext db = new(new DbContextOptionsBuilder<MarketEdgeDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly Guid tenant = Guid.NewGuid();
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly Clock clock = new();
    private readonly Mock<ITelegramTopicTestSender> sender = new(MockBehavior.Strict);
    private const string Token = "1234:synthetic_test_bot_token";
    private static readonly CatalogTopic Topic = new(null, 0, "Markets", "-1001234567890", 42, 1);
    private static readonly CatalogModelWrite Model = new(null, 0, "Swing", "https://example.openai.azure.com/openai/v1/responses",
        "swing-deployment", 2.000001m, 10m, 64_000, 2048, true, "synthetic-test-key", "gpt-5-mini");

    public void Dispose() => db.Dispose();

    private PortfolioCatalogController Controller(bool enabled = true, bool authEnabled = true, bool signedIn = true,
        bool delegated = true, bool app = false, Guid? tokenTenant = null)
    {
        var claims = new List<Claim> { new("oid", Guid.NewGuid().ToString()), new("tid", (tokenTenant ?? tenant).ToString()) };
        if (delegated) claims.Add(new("scp", "access_as_user"));
        if (app) claims.Add(new("idtyp", "app"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Portfolios:Enabled"] = enabled.ToString() }).Build();
        return new(db, clock, new AuthOptions { Enabled = authEnabled, TenantId = tenant.ToString() }, config, keys, sender.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity(claims, signedIn ? "test" : null)) }
            }
        };
    }

    private static async Task Rejected(int status, Func<Task> action) =>
        Assert.Equal(status, (await Assert.ThrowsAsync<PortfolioError>(action)).Status);

    private sealed class TelegramReads(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.telegram.org", uri.Host);
            Assert.Equal(HttpMethod.Post, request.Method);
            var method = uri.Segments.Last();
            Assert.Contains(method, new[] { "getMe", "getChat" });
            Methods.Add(method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (method == "getChat") Assert.Equal(-1001234567890, body.GetProperty("chat_id").GetInt64());
            return respond(method);
        }
    }

    private static HttpResponseMessage TelegramResult(object result) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { ok = true, result })
    };

    [Fact]
    public async Task TelegramIdentityReadsTheSavedBotAndEachCurrentGroupOnceWithoutSendingOrReturningSecrets()
    {
        var controller = Controller();
        await controller.SaveBot(new(0, Token), default);
        foreach (var thread in new[] { 42, 55 })
            db.Add(new PortfolioDestination { Id = Guid.NewGuid(), TenantId = tenant, Name = "Swing",
                ChatId = -1001234567890, ThreadId = thread, Enabled = true, BotVersion = 1, Version = 1 });
        db.Add(new PortfolioDestination { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Other tenant",
            ChatId = -10022, ThreadId = 10, Enabled = true, BotVersion = 1, Version = 1 });
        await db.SaveChangesAsync();
        var handler = new TelegramReads(method => method == "getMe"
            ? TelegramResult(new { id = 1234, is_bot = true, first_name = "Market", last_name = "Bot", username = "MarketBot" })
            : TelegramResult(new { id = -1001234567890, type = "supergroup", is_forum = true, title = "Trading desk", invite_link = Token }));
        using var http = new HttpClient(handler);
        var reader = new TelegramIdentityReader(http);
        await Rejected(403, () => Controller(tokenTenant: Guid.NewGuid()).TelegramIdentity(reader, default));
        var info = await controller.TelegramIdentity(reader, default);
        Assert.Equal(["getMe", "getChat"], handler.Methods);
        Assert.Equal(("1234", "Market Bot", "MarketBot"), (info.BotId, info.Name, info.Username));
        Assert.Equal("Trading desk", info.GroupTitles["-1001234567890"]);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(info));
        sender.VerifyNoOtherCalls();

        await controller.SaveBot(new(1, Token + "_rotated"), default);
        Assert.Empty((await controller.TelegramIdentity(reader, default)).GroupTitles);
        Assert.Equal(["getMe", "getChat", "getMe"], handler.Methods);
    }

    [Fact]
    public async Task UnconfirmedTelegramIdentitiesNeverMislabelTheSavedBotOrGroup()
    {
        using var wrongBot = new HttpClient(new TelegramReads(_ =>
            TelegramResult(new { id = 9999, is_bot = true, first_name = "Other", username = "OtherBot" })));
        var mismatch = await new TelegramIdentityReader(wrongBot).ReadAsync(Token, 1, [-1001234567890], default);
        Assert.Equal("1234", mismatch.BotId);
        Assert.Null(mismatch.Username);
        Assert.Empty(mismatch.GroupTitles);

        using var wrongGroup = new HttpClient(new TelegramReads(method => method == "getMe"
            ? TelegramResult(new { id = 1234, is_bot = true, first_name = "Market", username = "MarketBot" })
            : TelegramResult(new { id = -10022, type = "supergroup", is_forum = true, title = "Wrong group" })));
        var partial = await new TelegramIdentityReader(wrongGroup).ReadAsync(Token, 1, [-1001234567890], default);
        Assert.Equal("MarketBot", partial.Username);
        Assert.Empty(partial.GroupTitles);

        using var offline = new HttpClient(new TelegramReads(_ => throw new HttpRequestException(Token)));
        var unavailable = await new TelegramIdentityReader(offline).ReadAsync(Token, 1, [-1001234567890], default);
        Assert.Null(unavailable.Name);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(unavailable));
    }

    [Fact]
    public async Task OnlyDelegatedUsersInConfiguredTenantCanReadOrChangeSettings()
    {
        await Rejected(404, () => Controller(enabled: false).Get(default));
        await Rejected(401, () => Controller(authEnabled: false).SaveModel(Model, default));
        await Rejected(401, () => Controller(signedIn: false).Get(default));
        await Rejected(403, () => Controller(delegated: false, app: true).SaveBot(new(0, Token), default));
        await Rejected(403, () => Controller(app: true).Get(default));
        await Rejected(403, () => Controller(tokenTenant: Guid.NewGuid()).TestTopic(Topic, default));
        sender.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UsersShareModelEditsButNeverReadKeysOrMoveThemToAnotherEndpoint()
    {
        var alice = Controller();
        var bob = Controller();
        await alice.SaveModel(Model, default);
        var row = await db.Set<PortfolioModel>().SingleAsync();
        var ciphertext = row.ProtectedKey;
        Assert.DoesNotContain(Model.ApiKey!, ciphertext);
        Assert.Equal(Model.ApiKey, PortfolioProtection.Model(keys, row).Unprotect(ciphertext));
        var saved = Assert.Single((await bob.Get(default)).Models);
        Assert.True(saved.KeyConfigured);
        Assert.DoesNotContain(Model.ApiKey!, JsonSerializer.Serialize(saved));
        Assert.DoesNotContain(ciphertext, JsonSerializer.Serialize(saved));
        Assert.DoesNotContain(Model.ApiKey!, Model.ToString());
        await Rejected(409, () => bob.SaveModel(Model with { Name = "swing" }, default));
        var edit = Model with { Id = saved.Id, Version = saved.Version, Enabled = false, ApiKey = "" };
        await bob.SaveModel(edit, default);
        Assert.Equal(ciphertext, row.ProtectedKey);
        Assert.False(Assert.Single((await alice.Get(default)).Models).Enabled);
        await Rejected(409, () => alice.SaveModel(edit, default));
        var move = edit with { Endpoint = "https://second.services.ai.azure.com/openai/v1/responses", Version = row.Version };
        await Rejected(400, () => alice.SaveModel(move, default));
        await alice.SaveModel(move with { ApiKey = "replacement" }, default);
        Assert.Throws<CryptographicException>(() => PortfolioProtection.Model(keys, row).Unprotect(ciphertext));
        Assert.Equal("replacement", PortfolioProtection.Model(keys, row).Unprotect(row.ProtectedKey));
    }

    [Fact]
    public async Task AstraSettingsCanBeSavedWithOrWithoutExplicitBaseModelWithoutReturningTheKey()
    {
        var request = Model with
        {
            Name = "GPT-6.3 Astra", Deployment = "gpt-6.3-astra", BaseModel = "gpt-6.3-astra",
            Endpoint = "https://example-6995-resource.services.ai.azure.com/openai/v1/responses",
            InputRate = 8, OutputRate = 40, ContextTokens = 64000, OutputTokens = 2048
        };
        await Controller().SaveModel(request, default);
        var saved = Assert.Single((await Controller().Get(default)).Models);
        Assert.Equal((request.Name, request.Deployment, request.BaseModel), (saved.Name, saved.Deployment, saved.BaseModel));
        Assert.Equal((8m, 40m, 64000, 2048), (saved.InputRate, saved.OutputRate, saved.ContextTokens, saved.OutputTokens));
        Assert.True(saved.Enabled && saved.KeyConfigured);
        Assert.DoesNotContain(request.ApiKey!, JsonSerializer.Serialize(saved));

        await Controller().SaveModel(request with { Id = saved.Id, Version = saved.Version, ApiKey = null, BaseModel = null }, default);
        await Rejected(422, () => Controller().SaveModel(request with { BaseModel = "gpt-6.3-unknown" }, default));
    }

    [Fact]
    public async Task InvalidResponsesUrlsKeysAndUnrepresentablePricingAreRejectedBeforeSaving()
    {
        var controller = Controller();
        foreach (var url in new[] {
            "http://example.openai.azure.com/openai/v1/responses", Model.Endpoint + "?api-key=x", Model.Endpoint + "#x",
            "https://u:p@example.openai.azure.com/openai/v1/responses", "https://example.openai.azure.com:8080/openai/v1/responses",
            "https://example.openai.azure.com.evil.test/openai/v1/responses", "https://example.openai.azure.com/other/../openai/v1/responses",
            "https://example.openai.azure.com/openai/v1/chat/completions", "https://extra.example.openai.azure.com/openai/v1/responses" })
            await Rejected(400, () => controller.SaveModel(Model with { Endpoint = url }, default));
        foreach (var invalid in new[] { Model with { ApiKey = null }, Model with { ApiKey = "invalid\r\nheader" },
            Model with { InputRate = 0.0000001m }, Model with { OutputRate = 0 }, Model with { OutputTokens = 15 },
            Model with { ContextTokens = Model.OutputTokens } })
            await Rejected(400, () => controller.SaveModel(invalid, default));
        Assert.Empty((await controller.Get(default)).Models);
    }

    [Fact]
    public async Task TestsAreBoundToUserTargetAndExpiryAndCannotBeReplayedAfterRetargeting()
    {
        var alice = Controller();
        var bob = Controller();
        await alice.SaveBot(new(0, Token), default);
        sender.Setup(s => s.TestAsync(Token, -1001234567890, It.IsAny<int>(), default)).Returns(Task.CompletedTask);
        var proof = await alice.TestTopic(Topic, default);
        var save = new CatalogTopicSave(Topic, proof.Receipt);
        await Rejected(400, () => bob.ConfirmTopic(save, default));
        await Rejected(400, () => alice.ConfirmTopic(save with { Destination = Topic with { MessageThreadId = 12 } }, default));
        await Rejected(400, () => alice.ConfirmTopic(save with { Receipt = "not-a-proof" }, default));
        clock.Now = proof.ExpiresAt;
        await Rejected(400, () => alice.ConfirmTopic(save, default));
        Assert.Empty((await alice.Get(default)).Destinations);
        var fresh = new CatalogTopicSave(Topic, (await alice.TestTopic(Topic, default)).Receipt);
        await alice.ConfirmTopic(fresh, default);
        var route = Assert.Single((await bob.Get(default)).Destinations);
        await Rejected(409, () => bob.TestTopic(Topic with { Name = "Duplicate" }, default));
        var edit = Topic with { Id = route.Id, Version = route.Version, MessageThreadId = 100 };
        var edited = new CatalogTopicSave(edit, (await bob.TestTopic(edit, default)).Receipt);
        await bob.ConfirmTopic(edited, default);
        await Rejected(409, () => alice.ConfirmTopic(fresh, default));
        await Rejected(409, () => bob.ConfirmTopic(edited, default));
        var changed = Assert.Single((await alice.Get(default)).Destinations);
        Assert.Equal(100, changed.MessageThreadId);
        await Rejected(409, () => alice.DisableTopic(route.Id, new(route.Version), default));
        await alice.DisableTopic(changed.Id, new(changed.Version), default);
        Assert.False(Assert.Single((await alice.Get(default)).Destinations).Enabled);
    }

    [Fact]
    public async Task BotRotationInvalidatesVerifiedDestinationsAndOutstandingTestsWithoutRevealingToken()
    {
        var controller = Controller();
        await controller.SaveBot(new(0, Token), default);
        var bot = await db.Set<PortfolioBot>().SingleAsync();
        Assert.DoesNotContain(Token, bot.ProtectedToken);
        Assert.DoesNotContain(Token, new CatalogBotWrite(1, Token).ToString());
        sender.Setup(s => s.TestAsync(Token, -1001234567890, It.IsAny<int>(), default)).Returns(Task.CompletedTask);
        await controller.ConfirmTopic(new(Topic, (await controller.TestTopic(Topic, default)).Receipt), default);
        var second = Topic with { MessageThreadId = 55 };
        var outstanding = await controller.TestTopic(second, default);
        await Rejected(409, () => controller.SaveBot(new(0, Token), default));
        await controller.SaveBot(new(1, Token + "_rotated"), default);
        await Rejected(409, () => controller.ConfirmTopic(new(second, outstanding.Receipt), default));
        var catalog = await controller.Get(default);
        Assert.False(Assert.Single(catalog.Destinations).Enabled);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(catalog));
        Assert.DoesNotContain(bot.ProtectedToken, JsonSerializer.Serialize(catalog));
        Assert.Equal(2, catalog.BotVersion);
        var route = await db.Set<PortfolioDestination>().SingleAsync();
        route.Enabled = true;
        await db.SaveChangesAsync();
        Assert.False(Assert.Single((await controller.Get(default)).Destinations).Enabled);
    }

    [Fact]
    public async Task FailedTestDoesNotLeakTelegramTransportDetails()
    {
        var controller = Controller();
        await controller.SaveBot(new(0, Token), default);
        await Rejected(400, () => controller.TestTopic(Topic with { MessageThreadId = 1 }, default));
        await Rejected(400, () => controller.TestTopic(Topic with { ChatId = "-12345" }, default));
        sender.VerifyNoOtherCalls();
        sender.Setup(s => s.TestAsync(Token, -1001234567890, 42, default)).ThrowsAsync(new HttpRequestException(Token));
        var error = await Assert.ThrowsAsync<PortfolioError>(() => controller.TestTopic(Topic, default));
        Assert.Equal(422, error.Status);
        Assert.DoesNotContain(Token, error.ToString());
        Assert.Empty((await controller.Get(default)).Destinations);
    }
}
