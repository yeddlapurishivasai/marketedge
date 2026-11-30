using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Data;

internal static class TelegramSettingsConfiguration
{
    internal static void ConfigureTelegramSettings(this ModelBuilder builder)
    {
        var bots = builder.Entity<TelegramOwnerBot>();
        bots.ToTable("TelegramOwnerBots", "portfolio").HasKey(b => new { b.TenantId, b.OwnerId });
        bots.Property(b => b.Ciphertext).HasMaxLength(256);
        bots.HasIndex(b => b.IntegrationId).IsUnique();
        bots.HasIndex(b => b.BotUserId).IsUnique();
        var topics = builder.Entity<TelegramPortfolioTopic>();
        topics.ToTable("TelegramPortfolioTopics", "portfolio").HasKey(t => t.PortfolioId);
        topics.HasOne<TelegramOwnerBot>().WithMany().HasForeignKey(t => new { t.TenantId, t.OwnerId }).OnDelete(DeleteBehavior.NoAction);
        topics.HasOne<PaperPortfolio>().WithMany().HasForeignKey(t => new { t.TenantId, t.OwnerId, t.PortfolioId })
            .HasPrincipalKey(p => new { p.TenantId, p.OwnerId, p.Id }).OnDelete(DeleteBehavior.NoAction);
        topics.HasIndex(t => new { t.ChatId, t.MessageThreadId }).IsUnique().HasFilter("[ChatId] IS NOT NULL AND [MessageThreadId] IS NOT NULL");
        var codes = builder.Entity<TelegramLinkChallenge>();
        codes.ToTable("TelegramLinkChallenges", "portfolio").HasKey(c => c.Digest);
        codes.Property(c => c.Digest).HasColumnType("char(64)");
        codes.Property(c => c.Kind).HasColumnType("varchar(8)");
        codes.HasIndex(c => new { c.PortfolioId, c.Kind }).IsUnique();
        codes.HasOne<TelegramOwnerBot>().WithMany().HasForeignKey(c => new { c.TenantId, c.OwnerId }).OnDelete(DeleteBehavior.NoAction);
        codes.HasOne<PaperPortfolio>().WithMany().HasForeignKey(c => new { c.TenantId, c.OwnerId, c.PortfolioId })
            .HasPrincipalKey(p => new { p.TenantId, p.OwnerId, p.Id }).OnDelete(DeleteBehavior.NoAction);
    }
}
