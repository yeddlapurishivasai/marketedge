using MarketEdge.Api.Models;
using Microsoft.AspNetCore.DataProtection;

namespace MarketEdge.Api.Services;

public static class PortfolioProtection
{
    public static IDataProtector Model(IDataProtectionProvider provider, PortfolioModel model) =>
        provider.CreateProtector($"MarketEdge.Foundry.v1:{model.TenantId:D}:{model.Id:D}:{model.Endpoint}");

    public static IDataProtector Bot(IDataProtectionProvider provider, PortfolioBot bot) =>
        provider.CreateProtector($"MarketEdge.Telegram.v1:{bot.TenantId:D}");
}
