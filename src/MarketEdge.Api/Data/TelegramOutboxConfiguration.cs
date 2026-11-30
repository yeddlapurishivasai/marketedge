using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Data;

internal static class TelegramOutboxConfiguration
{
    internal static void ConfigureTelegramOutbox(this ModelBuilder builder)
    {
        var deliveries = builder.Entity<TelegramDelivery>();
        deliveries.ToTable("TelegramOutbox", "portfolio");
        deliveries.HasOne<PaperPortfolio>().WithMany().HasForeignKey(x => x.PortfolioId).OnDelete(DeleteBehavior.NoAction);
        deliveries.HasOne<TelegramOwnerBot>().WithMany().HasForeignKey(x => x.IntegrationId)
            .HasPrincipalKey(x => x.IntegrationId).OnDelete(DeleteBehavior.NoAction);
        deliveries.Property(x => x.Status).HasMaxLength(16).IsUnicode(false);
        deliveries.Property(x => x.Kind).HasMaxLength(24).IsUnicode(false);
        deliveries.Property(x => x.Message).HasMaxLength(1600);
        deliveries.HasIndex(x => new { x.PortfolioId, x.Kind, x.ReceiptId }).IsUnique();
    }
}
