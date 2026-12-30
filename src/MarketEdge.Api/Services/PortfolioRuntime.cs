using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MarketEdge.Portfolios.Worker.Execution;
using MarketEdge.Api.Services.Scalping;

namespace MarketEdge.Api.Services;

public static class PortfolioRuntime
{
    public static void AddPortfolioRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        var protection = services.AddDataProtection().SetApplicationName("MarketEdge.Brokers");
        if (configuration["Portfolios:KeyDirectory"] is { Length: > 0 } folder)
        {
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                throw new InvalidOperationException("The protected portfolio key directory is not mounted.");
            protection.PersistKeysToFileSystem(new DirectoryInfo(folder));
            if (configuration["Portfolios:KeyCertificateThumbprint"] is { Length: > 0 } certificate)
                protection.ProtectKeysWithCertificate(certificate);
        }
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<ExecutionLedger>(o => o.UseSqlServer(configuration.GetConnectionString("MarketEdge")));
        services.AddSingleton(sp =>
        {
            var policy = configuration.GetSection("Portfolios:Live").Get<LiveTrading>() ?? new();
            if (!sp.GetRequiredService<IHostEnvironment>().IsProduction() ||
                !configuration.GetValue<bool>("Portfolios:Enabled") ||
                !configuration.GetValue<bool>("Portfolios:ScalpingEnabled"))
            {
                policy.Enabled = false;
                policy.SahiVerified = false;
            }
            return policy;
        });
        services.AddScoped<PortfolioService>();
        services.AddScoped<SwingPortfolioContextService>();
        services.AddScoped<BrokerSessions>();
        services.AddScoped<BrokerCandles>();
        services.AddSingleton<ITelegramTopicTestSender, TelegramTopicTestSender>();
        services.AddSingleton<SahiCandleClient>();
        services.AddHttpClient(nameof(SahiCandleClient), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 48 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        }).RemoveAllLoggers();
        services.AddKiteSwingCandleClient();
        services.AddHttpClient<IManualYahooCandle, ManualYahooCandle>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(8);
            c.MaxResponseContentBufferSize = 128 * 1024;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MarketEdge-Paper/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
    }
}
