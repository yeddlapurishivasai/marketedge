using HttpStatusCode = System.Net.HttpStatusCode;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Controllers;
using MarketEdge.Api.Data;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using MarketEdge.Portfolios.Worker.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketEdge.Api.E2ETests;

[Collection("Portfolio Telegram SQL")]
public sealed class MarketEdgeAccessTests
{
    [PortfolioSqlFact]
    public async Task Tenant_members_can_read_shared_engines_but_only_admins_operate_and_only_selected_users_can_start()
    {
        var fixture = new SwingPortfolioPaperFlowFixture(true);
        var owner = new PortfolioActor(Guid.NewGuid(), Guid.NewGuid());
        var guest = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var day = new DateOnly(2026, 12, 17);
        var hours = FeedHours.For("india", day);
        fixture.Clock.Now = hours.Open.AddMinutes(30);
        await using var db = fixture.Open();
        var conn = db.Database.GetConnectionString();
        var service = new PortfolioService(db, fixture.Clock);
        var engine = await service.CreateAsync(owner, new("Shared", "india", 50000, "private", null, ScalpSession.Strategy), default);
        var swing = await service.CreateAsync(owner, new("Paper only", "us", 1000, "private", null), default);
        var account = new BrokerAccount { TenantId = owner.TenantId, OwnerId = guest, Broker = "zerodha", Label = "Personal",
            Status = "connected", BrokerUserId = Guid.NewGuid().ToString("N"), LoginAt = hours.Open,
            ExpiresAt = hours.Close, ProtectedToken = "fixture", ProtectedCredentials = "fixture" };
        var keys = new EphemeralDataProtectionProvider();
        var sessions = new BrokerSessions(db, keys, fixture.Clock);
        var sahi = await sessions.ConfigureAsync(owner, null, new("sahi", "Personal Sahi", "pk_test", "sahi_sk_test", false), default);
        var linked = await sessions.GetAsync(owner, sahi.Id, default);
        await sessions.ConnectAsync(linked, new("S01", "read", hours.Close), default);
        db.AddRange(account,
            new PortfolioAutomation { TenantId = owner.TenantId, PortfolioId = engine.Id, Session = day, StartedAt = hours.Open, Version = 1 },
            new ScalpConfiguration { PortfolioId = engine.Id, Lots = 1, ModelVersion = 1 });
        await db.SaveChangesAsync();
        db.Add(new ScalpRun { PortfolioId = engine.Id, Session = day, CreatedAt = hours.Open, Status = "running",
            ModelName = "hidden", Deployment = "hidden", Lots = 1, DailyBudget = 1, LeaseUntil = hours.Close });
        await db.SaveChangesAsync();
        await using var ledger = new ExecutionLedger(new DbContextOptionsBuilder<ExecutionLedger>().UseSqlServer(conn).Options);
        if (!await ledger.Set<PortfolioExchangeSession>().AnyAsync(x => x.Market == "india" && x.Date == day))
        {
            ledger.Add(new PortfolioExchangeSession("india", day, hours.Open, hours.Close, "test", hours.Open));
            await ledger.SaveChangesAsync();
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Portfolios:Enabled"] = "true" });
        builder.Services.AddSingleton(new AuthOptions { Enabled = true, TenantId = owner.TenantId.ToString() });
        builder.Services.AddSingleton(new SpaAuthConfig(true, "fixture", "fixture", ["access_as_user"]));
        builder.Services.AddSingleton(new MarketEdgeAccess(owner.TenantId, owner.PrincipalId));
        builder.Services.AddSingleton<IDataProtectionProvider>(keys);
        builder.Services.AddScoped<BrokerSessions>();
        builder.Services.AddSingleton<TimeProvider>(fixture.Clock);
        builder.Services.AddSingleton(new LiveTrading { Enabled = true, ZerodhaVerified = true, RegisteredEgress = true, PolicyVersion = "fixture",
            SahiVerified = true, SahiAccountId = sahi.Id, SahiTargetPercent = 25,
            MaxLots = 3, MaxUnits = 200, MaxEntries = 2, MaxDebit = 5000, MaxDailyLoss = 5000,
            StopPercent = 15, LimitOffset = .05m, EmergencyDiscountPercent = 2 });
        builder.Services.AddDbContext<MarketEdgeDbContext>(o => o.UseSqlServer(conn));
        builder.Services.AddDbContext<ExecutionLedger>(o => o.UseSqlServer(conn));
        builder.Services.AddScoped<PortfolioService>();
        builder.Services.AddScoped<PortfolioExceptionFilter>();
        builder.Services.AddControllers(o => o.Conventions.Add(new PaperPortfolioRoutes())).AddApplicationPart(typeof(PortfoliosController).Assembly);
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tid", ctx.Request.Headers["tenant"].ToString()),
                new Claim("oid", ctx.Request.Headers["person"].ToString()), new Claim("scp", "access_as_user")], "test"));
            await next();
        });
        app.UseMiddleware<MarketEdgeAccessMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        var client = app.GetTestClient();
        void Login(Guid id, Guid? tenant = null)
        {
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("person", id.ToString());
            client.DefaultRequestHeaders.Add("tenant", (tenant ?? owner.TenantId).ToString());
        }
        var path = $"/api/portfolios/{engine.Id}";
        var execution = path + "/execution";
        Login(owner.PrincipalId, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Login(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Login(owner.PrincipalId);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("canManage").GetBoolean());
        const string users = "/api/admin/users/";
        var add = new ChangeAccess("User", true, 0, "  Alex O'Neil  ");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(users + "not-an-oid", add)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(users + Guid.Empty, add)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(users + owner.PrincipalId, add)).StatusCode);
        foreach (var invalid in new[] { add with { DisplayName = "  " }, add with { DisplayName = new string('A', 257) },
            add with { DisplayName = null }, add with { Role = "Owner" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(users + guest, invalid)).StatusCode);
        (await client.PutAsJsonAsync(users + guest, add)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(users + admin, new ChangeAccess("Admin", true, 0, "Operator"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(users + guest, add with { Role = "Admin" })).StatusCode);
        var members = (await client.GetFromJsonAsync<JsonElement>(users)).GetProperty("users");
        var added = Assert.Single(members.EnumerateArray(), u => u.GetProperty("objectId").GetGuid() == guest);
        Assert.Equal("Alex O'Neil", added.GetProperty("displayName").GetString());
        Assert.Equal("User", added.GetProperty("role").GetString());
        var audit = await db.MarketEdgeAccessChanges.SingleAsync(x => x.TenantId == owner.TenantId && x.ObjectId == guest);
        Assert.Equal(owner.PrincipalId, audit.ActorId);
        (await client.PutAsJsonAsync(execution, new { accountId = sahi.Id, lots = 1 })).EnsureSuccessStatusCode();
        var sahiView = await client.GetFromJsonAsync<JsonElement>(execution);
        var sahiSelection = sahiView.GetProperty("selection").GetProperty("version").GetGuid();
        Assert.Contains("order access", sahiView.GetProperty("blocker").GetString());
        var startSahi = new LiveCommand(sahiSelection, 25);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(execution + "/start", startSahi)).StatusCode);
        await sessions.ConnectAsync(linked, new("S01", "trading", hours.Close, true), default);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(execution + "/start", new LiveCommand(sahiSelection, 20))).StatusCode);
        (await client.PostAsJsonAsync(execution + "/start", startSahi)).EnsureSuccessStatusCode();
        var terms = await ledger.Set<Authorization>().SingleAsync(x => x.PortfolioId == engine.Id && x.AccountId == sahi.Id);
        Assert.Equal(25, terms.TargetPercent);
        Assert.Equal(15, terms.StopPercent);
        (await client.PutAsJsonAsync(users + guest, new ChangeAccess("Admin", true, 1))).EnsureSuccessStatusCode();
        Login(guest);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("canManage").GetBoolean());
        Login(owner.PrincipalId);
        (await client.PutAsJsonAsync(users + guest, new ChangeAccess("User", true, 2))).EnsureSuccessStatusCode();
        Login(guest);
        Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement>("/api/portfolios")).GetArrayLength());
        Assert.DoesNotContain("private", await client.GetStringAsync(path));
        Assert.DoesNotContain("hidden", await client.GetStringAsync(path + "/scalping"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(users + Guid.NewGuid(), add)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/portfolios/catalog")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/jobs/3/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path + "/scalping/pause", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/portfolios/{swing.Id}/execution")).StatusCode);
        var select = new { accountId = account.Id, lots = 2 };
        (await client.PutAsJsonAsync(execution, select)).EnsureSuccessStatusCode();
        var saved = await client.GetFromJsonAsync<JsonElement>(execution);
        var version = saved.GetProperty("selection").GetProperty("version").GetGuid();
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("approval").ValueKind);
        (await client.PostAsJsonAsync(execution + "/start", new { version })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(execution + "/start", new { version })).StatusCode);
        var approved = await client.GetFromJsonAsync<JsonElement>(execution);
        var stop = new { version = approved.GetProperty("approval").GetProperty("version").GetGuid() };
        Login(admin);
        Assert.Equal(JsonValueKind.Null, (await client.GetFromJsonAsync<JsonElement>(execution)).GetProperty("selection").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(execution, select)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(execution + "/stop", stop)).StatusCode);
        (await client.PostAsJsonAsync(path + "/scalping/pause", new { version = 1 })).EnsureSuccessStatusCode();
        Login(guest);
        (await client.PostAsJsonAsync(execution + "/stop", stop)).EnsureSuccessStatusCode();
        Login(owner.PrincipalId);
        (await client.PutAsJsonAsync(users + guest, new ChangeAccess("User", false, 3))).EnsureSuccessStatusCode();
        Login(guest);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.NotNull((await ledger.Set<Authorization>().SingleAsync(x => x.PortfolioId == engine.Id && x.AccountId == account.Id)).RevokedAt);
        Assert.Null((await ledger.Set<Authorization>().AsNoTracking().SingleAsync(x => x.Id == terms.Id)).RevokedAt);
        Assert.Equal(0, await ledger.Set<ExecutionIntent>().CountAsync(i => i.BrokerUserId == account.BrokerUserId));
    }
}
