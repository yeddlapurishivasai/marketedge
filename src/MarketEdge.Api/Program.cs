using Azure.Storage.Queues;
using MarketEdge.Api.Authentication;
using MarketEdge.Api.Data;
using MarketEdge.Api.Observability;
using MarketEdge.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.DataProtection;
using MarketEdge.Api.Controllers;

var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry file logging (OS-specific dir, daily rotation, 7-day retention)
builder.AddMarketEdgeLogging();

// Azure Entra ID authentication (disabled by default via AzureAd:Enabled)
builder.AddMarketEdgeAuth();

// EF Core (no migrations - schema managed by SQL project)
builder.Services.AddDbContext<MarketEdgeDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("MarketEdge")));

// Azure Storage Queue
var storageConnectionString = builder.Configuration.GetValue<string>("AzureStorage:ConnectionString")
    ?? "UseDevelopmentStorage=true";
var queueName = builder.Configuration.GetValue<string>("AzureStorage:QueueName")
    ?? "stage-analysis-jobs";
builder.Services.AddSingleton(_ => new QueueClient(storageConnectionString, queueName));

// Services
builder.Services.AddScoped<ISectorService, SectorService>();
builder.Services.AddScoped<IStockService, StockService>();
builder.Services.AddScoped<IJobService, JobService>();
builder.Services.AddScoped<IStage4AnalysisService, Stage4AnalysisService>();
builder.Services.AddScoped<IIngestionService, IngestionService>();
builder.Services.AddScoped<ILookupService, LookupService>();
builder.Services.AddScoped<IScannerService, ScannerService>();
builder.Services.AddScoped<IFundamentalsService, FundamentalsService>();
builder.Services.AddScoped<IAiStockAnalysisService, AiStockAnalysisService>();
builder.Services.Configure<AzureAiFoundryOptions>(builder.Configuration.GetSection(AzureAiFoundryOptions.SectionName));
builder.Services.AddSingleton<IAiAnalysisCostCalculator, AiAnalysisCostCalculator>();
builder.Services.AddScoped<IAiInvestmentAnalysisStore, AiInvestmentAnalysisStore>();
builder.Services.AddScoped<IAiAnalysisCandidateService, AiAnalysisCandidateService>();
builder.Services.AddScoped<IAiAnalysisBatchService, AiAnalysisBatchService>();
builder.Services.Configure<AiAnalysisScheduleOptions>(
    builder.Configuration.GetSection(AiAnalysisScheduleOptions.SectionName));
builder.Services.AddHttpClient<IAzureAiFoundryClient, AzureAiFoundryClient>(client =>
    client.Timeout = TimeSpan.FromMinutes(5));
builder.Services.AddScoped<IAiInvestmentAnalysisRunner, AiInvestmentAnalysisRunner>();
builder.Services.AddScoped<IBreakoutsService, BreakoutsService>();
builder.Services.AddScoped<IMarketRegimeService, MarketRegimeService>();
builder.Services.AddScoped<SwingShadowReadinessService>();
builder.Services.AddScoped<SwingPortfolioContextService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PortfolioService>();
builder.Services.AddHttpClient<IOfficialExchangeCalendar, OfficialExchangeCalendar>(client => {
    client.Timeout = TimeSpan.FromSeconds(30);
    client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketEdge-Calendar/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<TelegramSettingsService>();
builder.Services.AddSingleton<TelegramTokenCipher>();
builder.Services.AddSingleton<ITelegramTopicTestSender, TelegramTopicTestSender>();
builder.Services.AddScoped<PortfolioExceptionFilter>();
builder.Services.AddDataProtection().SetApplicationName("MarketEdge.Brokers");
builder.Services.AddScoped<BrokerSessions>();
builder.Services.AddScoped<BrokerCandles>();
builder.Services.AddScoped<BrokerExceptionFilter>();
builder.Services.AddHttpClient<BrokerLoginClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.MaxResponseContentBufferSize = 64 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false, UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.All
}).RemoveAllLoggers();
builder.Services.AddSingleton<SahiCandleClient>();
builder.Services.AddHttpClient(nameof(SahiCandleClient), client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.MaxResponseContentBufferSize = 48 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false, UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
}).RemoveAllLoggers();
builder.Services.AddKiteSwingCandleClient();
builder.Services.AddHttpClient<IManualYahooCandle, ManualYahooCandle>(c => {
    c.Timeout = TimeSpan.FromSeconds(8);
    c.MaxResponseContentBufferSize = 128 * 1024;
    c.DefaultRequestHeaders.UserAgent.ParseAdd("MarketEdge-Paper/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddHostedService<ScannerScheduleService>();
builder.Services.AddHostedService<FundamentalsScheduleService>();
builder.Services.AddHostedService<Stage2ScheduleService>();
builder.Services.AddHostedService<Stage4ScheduleService>();
builder.Services.AddHostedService<MarketRegimeScheduleService>();
builder.Services.AddHostedService<AiAnalysisBatchProcessor>();
builder.Services.AddHostedService<AiAnalysisScheduleService>();

// API
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    var scheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste a JWT access token (user or client-credentials).",
        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
    };
    options.AddSecurityDefinition("Bearer", scheme);
    options.AddSecurityRequirement(new OpenApiSecurityRequirement { [scheme] = Array.Empty<string>() });
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapFallback("/api/{**path}", () => Results.NotFound()).WithDisplayName("Unknown API route");
// The SPA shell must load anonymously so MSAL can run and sign the user in;
// without this the global auth FallbackPolicy returns 401 for '/' and every
// client-side route. Protected data still lives behind /api/* (bearer token).
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

// Make Program accessible to WebApplicationFactory in test projects
public partial class Program { }
