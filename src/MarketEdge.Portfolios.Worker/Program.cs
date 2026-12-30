using MarketEdge.Api.Data;
using MarketEdge.Api.Services;
using MarketEdge.Api.Services.Scalping;
using MarketEdge.Portfolios.Worker;
using MarketEdge.Portfolios.Worker.Execution;
using MarketEdge.Api.Authentication;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var enabled = config.GetValue<bool>("Portfolios:Enabled");
if (enabled)
{
    if (builder.Environment.IsProduction() && !MarketEdgeAccess.From(config).Configured)
        throw new InvalidOperationException("Configure AzureAd:TenantId and MarketEdge:RootAdminObjectId for the portfolio worker.");
    if (string.IsNullOrWhiteSpace(config.GetConnectionString("MarketEdge")))
        throw new InvalidOperationException("Configure the portfolio database connection.");
    if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(config["Portfolios:KeyDirectory"]))
        throw new InvalidOperationException("Mount the shared protected portfolio key directory.");
    builder.Services.AddDbContext<MarketEdgeDbContext>(o => o.UseSqlServer(config.GetConnectionString("MarketEdge")));
    builder.Services.AddPortfolioRuntime(config);
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<CandleReads>();
    builder.Services.AddScoped<PortfolioJobs>();
    builder.Services.AddScoped<PortfolioNotifications>();
    builder.Services.AddHttpClient("portfolio-foundry", c =>
    {
        c.Timeout = TimeSpan.FromMinutes(5);
        c.MaxResponseContentBufferSize = 256 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null
    }).RemoveAllLoggers();
    builder.Services.AddHostedService<PortfolioDispatcher>();
    builder.Services.AddHostedService<OpeningCandleMonitor>();
    if (config.GetValue<bool>("Portfolios:ScalpingEnabled"))
    {
        builder.Services.AddScalpFeeds();
        builder.Services.AddHostedService<ScalpingDispatcher>();
        if (builder.Environment.IsProduction() && (config.GetValue<bool>("Portfolios:Live:ZerodhaVerified") ||
            config.GetValue<bool>("Portfolios:Live:SahiVerified")))
        {
            var access = MarketEdgeAccess.From(config);
            builder.Services.AddSingleton(access);
            builder.Services.AddHostedService<ExecutionDispatcher>();
        }
    }
}
var app = builder.Build();
app.MapGet("/", () => new { service = "MarketEdge.Portfolios.Worker", enabled });
if (enabled)
    app.MapGet("/health", async (MarketEdgeDbContext db, CancellationToken ct) =>
        await db.Set<MarketEdge.Api.Models.PortfolioHeartbeat>().AnyAsync(h => h.Id == 1 &&
            h.At > DateTimeOffset.UtcNow.AddMinutes(-2), ct) ? Results.Ok() : Results.StatusCode(503));
else
{
    app.Logger.LogWarning("Portfolio processing disabled by configuration.");
    app.MapGet("/health", () => Results.Json(new { status = "disabled" }, statusCode: 503));
}
app.Run();
