using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

public sealed partial class TelegramSettingsTests
{
    [PortfolioSqlFact]
    public async Task SettingsAndPlannerReadsAreBoundToTenantPrincipalAndPortfolio()
    {
        await using var s = await Scenario.CreateAsync();
        var empty = await s.Settings(s.India);
        Assert.False(empty.GetProperty("botConfigured").GetBoolean());
        Assert.False(empty.GetProperty("linked").GetBoolean());
        Assert.False(empty.GetProperty("enabled").GetBoolean());
        var configured = await s.Put(s.India, empty, token: s.Token);
        Assert.True(configured.GetProperty("botConfigured").GetBoolean());
        Assert.False(configured.GetProperty("enabled").GetBoolean());
        Assert.Equal(s.BotId, configured.GetProperty("botUserId").ToString());
        Assert.True(configured.GetProperty("notifyPlans").GetBoolean());
        Assert.False(configured.GetProperty("notifyTrades").GetBoolean());
        var session = await s.Session();
        Assert.Equal(s.Token, session.GetProperty("token").GetString());
        Assert.Equal(s.BotId, session.GetProperty("botUserId").ToString());
        Assert.Equal(Bot(configured), Bot(session));

        var planner = await s.PlannerSettings(s.India);
        Assert.Equal("india", planner.GetProperty("market").GetString());
        Assert.Equal("india_swing", planner.GetProperty("agentAlias").GetString());
        Assert.False(planner.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, planner.GetProperty("chatId").ValueKind);
        Assert.Equal(JsonValueKind.Null, planner.GetProperty("topicId").ValueKind);

        // Same tenant/different principal and same object ID/different tenant are both strangers.
        foreach (var other in new[] { s.Users.Owner with { Oid = Guid.NewGuid() }, s.Users.Owner with { Tid = Guid.NewGuid() } })
        {
            await s.Denied(other, HttpMethod.Get, SettingsPath(s.India), null, HttpStatusCode.NotFound);
            await s.Denied(other, HttpMethod.Put, SettingsPath(s.India), Write(configured, true), HttpStatusCode.NotFound);
            await s.Denied(other, HttpMethod.Post, ChallengePath(s.India), ChallengeBody("owner", configured), HttpStatusCode.NotFound);
        }
        await s.Denied(s.Users.Planner with { Oid = Guid.NewGuid() }, HttpMethod.Get, PlannerPath(s.India), null, HttpStatusCode.NotFound);
        await s.Denied(s.Users.Planner with { Tid = Guid.NewGuid() }, HttpMethod.Get, PlannerPath(s.India), null, HttpStatusCode.NotFound);
        await s.Denied(s.Users.Planner, HttpMethod.Get, PlannerPath(s.Us), null, HttpStatusCode.NotFound);
        Assert.False((await s.Settings(s.India)).GetProperty("linked").GetBoolean());
    }

    [PortfolioSqlFact]
    public async Task ExpiredCodesAndReplayedCodesCannotLinkOrRebind()
    {
        await using var s = await Scenario.CreateAsync();
        var configured = await s.Configure();
        var expired = await s.Challenge(s.India, "owner", configured);
        s.Fixture.Clock.Now = expired.GetProperty("expiresAt").GetDateTimeOffset().AddSeconds(1);
        await s.Session(); // Renew the listener independently of the challenge expiry.
        await s.RejectVerify(s.OwnerProof(configured, Code(expired)));
        Assert.False((await s.Settings(s.India)).GetProperty("linked").GetBoolean());

        var privateOnly = Code(await s.Challenge(s.India, "owner", configured));
        await s.RejectVerify(s.TopicProof(configured, privateOnly, 17));
        Assert.False((await s.Settings(s.India)).GetProperty("linked").GetBoolean());
        var linked = await s.LinkOwner(configured);
        Assert.Equal(s.Sender, linked.GetProperty("senderId").ToString());
        var challenge = await s.Challenge(s.India, "topic", linked);
        var proof = s.TopicProof(linked, Code(challenge), 17);
        await s.Verify(proof);
        var bound = await s.Settings(s.India);
        Assert.Equal(Bot(linked), Bot(bound));
        Assert.True(Route(bound) > Route(linked));
        Assert.False(bound.GetProperty("enabled").GetBoolean());
        // Use the current lease and bot generation: rejection must be due to the consumed code.
        await s.RejectVerify(proof with { MessageThreadId = 18 });
        var afterReplay = await s.Settings(s.India);
        Assert.Equal(Route(bound), Route(afterReplay));
        Assert.Equal(17, afterReplay.GetProperty("messageThreadId").GetInt32());
    }

    [PortfolioSqlFact]
    public async Task BindingNeedsLinkedSenderAndForumTopicAndCannotStealAnotherPortfoliosTopic()
    {
        await using var s = await Scenario.CreateAsync();
        var linked = await s.LinkOwner(await s.Configure());
        async Task RejectTopic(Func<TelegramVerifyRequest, TelegramVerifyRequest> change)
        {
            var challenge = await s.Challenge(s.India, "topic", linked);
            await s.RejectVerify(change(s.TopicProof(linked, Code(challenge), 17)));
            var unchanged = await s.Settings(s.India);
            Assert.Equal(Route(linked), Route(unchanged));
            Assert.False(unchanged.GetProperty("enabled").GetBoolean());
        }
        await RejectTopic(p => p with { SenderId = "951" });
        await RejectTopic(p => p with { ChatId = s.Sender, ChatType = "private", IsForum = false });
        await RejectTopic(p => p with { IsForum = false });
        await RejectTopic(p => p with { MessageThreadId = null });
        var india = await s.Bind(s.India, 17);
        Assert.Equal(s.Chat, india.GetProperty("chatId").ToString());
        await s.Denied(s.Users.Owner, HttpMethod.Put, SettingsPath(s.India), Write(linked, true), HttpStatusCode.Conflict);
        var enabled = await s.Put(s.India, india, enabled: true);
        var planner = await s.PlannerSettings(s.India);
        Assert.True(planner.GetProperty("enabled").GetBoolean());
        Assert.Equal(long.Parse(s.Chat, CultureInfo.InvariantCulture), planner.GetProperty("chatId").GetInt64());
        Assert.Equal(17, planner.GetProperty("topicId").GetInt32());
        Assert.Equal(Route(enabled), planner.GetProperty("revision").GetInt32());

        var us = await s.Settings(s.Us);
        var collision = await s.Challenge(s.Us, "topic", us);
        await s.RejectVerify(s.TopicProof(us, Code(collision), 17));
        Assert.Equal(Route(us), Route(await s.Settings(s.Us)));
        Assert.True((await s.Settings(s.India)).GetProperty("enabled").GetBoolean());
        Assert.Equal(18, (await s.Bind(s.Us, 18)).GetProperty("messageThreadId").GetInt32());
    }

    [PortfolioSqlFact]
    public async Task RelinkAndCredentialRotationFenceOldListenersChallengesAndAllEnabledRoutes()
    {
        await using var s = await Scenario.CreateAsync();
        var configured = await s.Configure();
        await s.LinkOwner(configured);

        foreach (var rotateCredential in new[] { false, true })
        {
            foreach (var (id, topic) in new[] { (s.India, 17), (s.Us, 18) })
            {
                var bound = await s.Bind(id, topic);
                Assert.True((await s.Put(id, bound, enabled: true)).GetProperty("enabled").GetBoolean());
            }
            var old = await s.Settings(s.India);
            var outstanding = Code(await s.Challenge(s.Us, "topic", await s.Settings(s.Us)));
            if (rotateCredential)
                await s.Put(s.India, old, token: s.Replacement);
            else
                await s.Verify(s.OwnerProof(old, Code(await s.Challenge(s.India, "owner", old))) with { SenderId = "702", ChatId = "702" });
            var fresh = await s.Settings(s.India);
            Assert.True(Bot(fresh) > Bot(old));
            await s.Denied(s.Users.Transport, HttpMethod.Post, $"{Transport}/heartbeat",
                new TelegramHeartbeatRequest(s.Listener, Bot(old), 999), HttpStatusCode.Conflict);
            await s.Denied(s.Users.Owner, HttpMethod.Put, SettingsPath(s.India),
                Write(fresh, false) with { BotVersion = Bot(old) }, HttpStatusCode.Conflict);
            await s.Denied(s.Users.Owner, HttpMethod.Post, ChallengePath(s.India),
                ChallengeBody("owner", fresh) with { BotVersion = Bot(old) }, HttpStatusCode.Conflict);

            var session = await s.Session();
            Assert.Equal(Bot(fresh), Bot(session));
            Assert.Equal(rotateCredential ? s.Replacement : s.Token, session.GetProperty("token").GetString());
            if (!rotateCredential) s.Sender = "702";
            await s.RejectVerify(s.TopicProof(fresh, outstanding, 20));
            foreach (var id in new[] { s.India, s.Us })
            {
                var disabled = await s.Settings(id);
                Assert.Equal(Bot(fresh), Bot(disabled));
                Assert.False(disabled.GetProperty("enabled").GetBoolean());
            }
            var planner = await s.PlannerSettings(s.India);
            Assert.False(planner.GetProperty("enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, planner.GetProperty("chatId").ValueKind);
            Assert.Equal(JsonValueKind.Null, planner.GetProperty("topicId").ValueKind);
        }
    }

    [PortfolioSqlFact]
    public async Task IdleCursorResetsAfterSevenDaysOfNoProgressAndOnlyANewBotStartsOverOnRotation()
    {
        await using var s = await Scenario.CreateAsync();
        var state = await s.Configure();
        var initial = s.Fixture.Clock.Now;
        var bot = Bot(state);
        Assert.Equal(501L, (await s.Heartbeat(bot, 501)).GetProperty("nextOffset").GetInt64());

        s.Fixture.Clock.Now = initial.AddDays(7).AddSeconds(-1);
        Assert.Equal(501L, (await s.Session()).GetProperty("nextOffset").GetInt64());
        Assert.Equal(501L, (await s.Heartbeat(bot, 501)).GetProperty("nextOffset").GetInt64());
        s.Fixture.Clock.Now = initial.AddDays(7);
        Assert.Equal(0L, (await s.Heartbeat(bot, 501)).GetProperty("nextOffset").GetInt64());
        Assert.Equal(12L, (await s.Heartbeat(bot, 12)).GetProperty("nextOffset").GetInt64());
        var rotated = await s.Put(s.India, state, token: s.Replacement);
        Assert.Equal(12L, (await s.Session()).GetProperty("nextOffset").GetInt64());

        // Distinct from the fixture's positive Int32 bot ID but inside Telegram's 52-bit range.
        var newId = long.Parse(s.BotId, CultureInfo.InvariantCulture) + int.MaxValue;
        await s.Put(s.India, rotated, token: $"{newId}:{new string('C', 40)}");
        var replacement = await s.Session();
        Assert.Equal(newId.ToString(CultureInfo.InvariantCulture), replacement.GetProperty("botUserId").GetString());
        Assert.Equal(0L, replacement.GetProperty("nextOffset").GetInt64());
    }

    [PortfolioSqlFact]
    public async Task OffsetSurvivesSessionRenewalAndOnlyTheCurrentListenerCanAdvanceIt()
    {
        await using var s = await Scenario.CreateAsync();
        var configured = await s.Configure();
        var bot = Bot(configured);
        var beat = await s.Heartbeat(bot, 501);
        Assert.Equal(501L, beat.GetProperty("nextOffset").GetInt64());
        Assert.NotEqual(JsonValueKind.Null, (await s.Settings(s.India)).GetProperty("heartbeatAt").ValueKind);
        var competitor = Guid.NewGuid();
        await s.Denied(s.Users.Transport, HttpMethod.Post, $"{Transport}/session",
            new TelegramSessionRequest(competitor), HttpStatusCode.Conflict);
        await s.Denied(s.Users.Transport, HttpMethod.Post, $"{Transport}/heartbeat",
            new TelegramHeartbeatRequest(competitor, bot, 999), HttpStatusCode.Conflict);
        Assert.Equal(501L, (await s.Heartbeat(bot, null)).GetProperty("nextOffset").GetInt64());
        Assert.Equal(501L, (await s.Session()).GetProperty("nextOffset").GetInt64());

        // Implementations may ignore or reject an out-of-order heartbeat; the durable offset must not regress.
        using var older = await SendAsync(s.Client, s.Users.Transport, HttpMethod.Post, $"{Transport}/heartbeat",
            new TelegramHeartbeatRequest(s.Listener, bot, 100));
        Assert.True(older.IsSuccessStatusCode || older.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict);
        Assert.Equal(501L, (await s.Session()).GetProperty("nextOffset").GetInt64());
        Assert.Equal(502L, (await s.Heartbeat(bot, 502)).GetProperty("nextOffset").GetInt64());

        s.Fixture.Clock.Now = s.Fixture.Clock.Now.AddDays(1);
        var successor = await s.Session(competitor);
        Assert.Equal(502L, successor.GetProperty("nextOffset").GetInt64());
        await s.Denied(s.Users.Transport, HttpMethod.Post, $"{Transport}/heartbeat",
            new TelegramHeartbeatRequest(s.Listener, bot, 999), HttpStatusCode.Conflict);
    }

    private static string SettingsPath(Guid id) => $"/api/portfolios/{id}/telegram/settings";
    private static string ChallengePath(Guid id) => $"/api/portfolios/{id}/telegram/challenge";
    private static string PlannerPath(Guid id) => $"/api/portfolios/{id}/agent/telegram/settings";
    private static int Bot(JsonElement state) => state.GetProperty("botVersion").GetInt32();
    private static int Route(JsonElement state) => state.GetProperty("routeVersion").GetInt32();
    private static string Code(JsonElement challenge) => challenge.GetProperty("code").GetString()!;
    private static TelegramSettingsWrite Write(JsonElement state, bool enabled, string? token = null) =>
        new(Bot(state), Route(state), enabled, true, false, token);
    private static TelegramChallengeRequest ChallengeBody(string kind, JsonElement state) => new(kind, Bot(state), Route(state));

    // Every HTTP request resolves a new scoped DbContext. Only the prefixed shared-memory SQL fixture can be opened.
    private sealed class Scenario(WebApplication app, Callers users, SwingPortfolioPaperFlowFixture fixture,
        Guid india, Guid us) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();
        public Callers Users => users;
        public SwingPortfolioPaperFlowFixture Fixture => fixture;
        public TelegramTokenCipher Cipher => app.Services.GetRequiredService<TelegramTokenCipher>();
        public Guid India => india;
        public Guid Us => us;
        public Guid Listener { get; } = Guid.NewGuid();
        public string Sender { get; set; } = "701";
        public string Chat { get; } = $"-100{RandomNumberGenerator.GetInt32(1_000_000, 10_000_000)}";
        public string BotId { get; } = RandomNumberGenerator.GetInt32(100_000_000, int.MaxValue).ToString(CultureInfo.InvariantCulture);
        public string Token => $"{BotId}:{new string('A', 40)}";
        public string Replacement => $"{BotId}:{new string('B', 40)}";
        private readonly List<string> _codes = [];

        public static async Task<Scenario> CreateAsync()
        {
            var fixture = new SwingPortfolioPaperFlowFixture(sharedMemoryOnly: true);
            var users = new Callers();
            var owner = new PortfolioActor(users.Owner.Tid, users.Owner.Oid);
            await using var db = fixture.Open();
            var portfolios = new PortfolioService(db, fixture.Clock);
            async Task<Guid> Create(string market) => (await portfolios.CreateAsync(owner,
                new($"Telegram fixture {market}", market, 100m, null, "fixture"), default)).Id;
            var india = await Create("india");
            var us = await Create("us");
            await portfolios.SetGrantAsync(owner, india, users.Planner.Oid, new(true, false), default);
            return new(await StartAsync(users, fixture), users, fixture, india, us);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }

        private async Task<JsonElement> Json(Caller caller, HttpMethod method, string path, object? body = null)
        {
            using var response = await SendAsync(Client, caller, method, path, body);
            response.EnsureSuccessStatusCode();
            var value = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (path != $"{Transport}/session") NoSecrets(value.GetRawText());
            return value;
        }

        private void NoSecrets(string body)
        {
            Assert.False(body.Contains(Token, StringComparison.Ordinal) || body.Contains(Replacement, StringComparison.Ordinal),
                "A response disclosed the synthetic bot credential.");
            Assert.False(_codes.Any(c => body.Contains(c, StringComparison.Ordinal)), "A response echoed a previously issued challenge.");
        }

        public async Task Denied(Caller caller, HttpMethod method, string path, object? body, params HttpStatusCode[] expected)
        {
            using var response = await SendAsync(Client, caller, method, path, body);
            Assert.Contains(response.StatusCode, expected);
            NoSecrets(await response.Content.ReadAsStringAsync());
        }

        private static JsonElement OwnerView(Guid id, JsonElement value)
        {
            Fields(value, "portfolioId", "botConfigured", "botUserId", "linked", "senderId", "chatId", "messageThreadId",
                "botVersion", "routeVersion", "enabled", "notifyPlans", "notifyTrades", "heartbeatAt");
            Assert.Equal(id, value.GetProperty("portfolioId").GetGuid());
            return value;
        }

        public async Task<JsonElement> Settings(Guid id) => OwnerView(id, await Json(users.Owner, HttpMethod.Get, SettingsPath(id)));
        public async Task<JsonElement> Put(Guid id, JsonElement state, bool enabled = false, string? token = null) =>
            OwnerView(id, await Json(users.Owner, HttpMethod.Put, SettingsPath(id), Write(state, enabled, token)));
        public async Task<JsonElement> PlannerSettings(Guid id)
        {
            var view = await Json(users.Planner, HttpMethod.Get, PlannerPath(id));
            Fields(view, "portfolioId", "market", "agentAlias", "enabled", "revision", "chatId", "topicId");
            Assert.Equal(id, view.GetProperty("portfolioId").GetGuid());
            return view;
        }

        public async Task<JsonElement> Session(Guid? listener = null)
        {
            var session = await Json(users.Transport, HttpMethod.Post, $"{Transport}/session", new TelegramSessionRequest(listener ?? Listener));
            Fields(session, "botVersion", "token", "routes", "nextOffset", "linkedSenderId", "botUserId");
            foreach (var property in session.EnumerateObject().Where(p => p.Name != "token"))
                NoSecrets(property.Value.GetRawText());
            return session;
        }

        public async Task<JsonElement> Heartbeat(int bot, long? offset)
        {
            var beat = await Json(users.Transport, HttpMethod.Post, $"{Transport}/heartbeat", new TelegramHeartbeatRequest(Listener, bot, offset));
            Fields(beat, "botVersion", "routes", "nextOffset", "linkedSenderId", "botUserId");
            return beat;
        }

        public async Task<JsonElement> Configure()
        {
            var state = await Put(India, await Settings(India), token: Token);
            Assert.Equal(Bot(state), Bot(await Session()));
            return state;
        }

        public async Task<JsonElement> Challenge(Guid id, string kind, JsonElement state)
        {
            var value = await Json(users.Owner, HttpMethod.Post, ChallengePath(id), ChallengeBody(kind, state));
            Fields(value, "code", "kind", "expiresAt");
            Assert.Equal(kind, value.GetProperty("kind").GetString());
            Assert.False(string.IsNullOrWhiteSpace(Code(value)));
            Assert.True(value.GetProperty("expiresAt").GetDateTimeOffset() > fixture.Clock.Now);
            _codes.Add(Code(value));
            return value;
        }

        public TelegramVerifyRequest OwnerProof(JsonElement state, string code) =>
            new(Listener, Bot(state), code, Sender, Sender, null, "private", false);
        public TelegramVerifyRequest TopicProof(JsonElement state, string code, int topic) =>
            new(Listener, Bot(state), code, Sender, Chat, topic, "supergroup", true);
        public async Task Verify(TelegramVerifyRequest proof)
        {
            using var response = await SendAsync(Client, users.Transport, HttpMethod.Post, $"{Transport}/verify", proof);
            response.EnsureSuccessStatusCode();
            NoSecrets(await response.Content.ReadAsStringAsync());
        }
        public Task RejectVerify(TelegramVerifyRequest proof) =>
            Denied(users.Transport, HttpMethod.Post, $"{Transport}/verify", proof,
                HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.Conflict, HttpStatusCode.Gone);

        public async Task<JsonElement> LinkOwner(JsonElement state)
        {
            await Verify(OwnerProof(state, Code(await Challenge(India, "owner", state))));
            var linked = await Settings(India);
            Assert.True(linked.GetProperty("linked").GetBoolean());
            Assert.True(Bot(linked) > Bot(state));
            Assert.Equal(Bot(linked), Bot(await Session()));
            return linked;
        }

        public async Task<JsonElement> Bind(Guid id, int topic)
        {
            var before = await Settings(id);
            await Verify(TopicProof(before, Code(await Challenge(id, "topic", before)), topic));
            var bound = await Settings(id);
            Assert.Equal(Bot(before), Bot(bound));
            Assert.True(Route(bound) > Route(before));
            Assert.False(bound.GetProperty("enabled").GetBoolean());
            return bound;
        }
    }
}
