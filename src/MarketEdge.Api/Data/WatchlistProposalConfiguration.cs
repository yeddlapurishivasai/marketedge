using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MarketEdge.Api.Data;

internal static class WatchlistProposalConfiguration
{
    internal static void ConfigureWatchlistProposals(this ModelBuilder builder)
    {
        var proposals = builder.Entity<WatchlistProposal>();
        proposals.ToTable("WatchlistProposals", "portfolio").HasKey(x => x.Id);
        proposals.Property(x => x.Id).ValueGeneratedNever();
        proposals.HasIndex(x => new { x.PortfolioId, x.SnapshotId }).IsUnique();
        proposals.HasOne<PortfolioPlan>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.PlanId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        proposals.Property(x => x.SnapshotId).HasColumnType("char(64)");
        proposals.Property(x => x.MaterialKey).HasColumnType("char(64)");
        proposals.Property(x => x.RequestHash).HasColumnType("char(64)");
        var promotions = builder.Entity<WatchlistPromotion>();
        promotions.ToTable("WatchlistPromotions", "portfolio").HasKey(x => x.Id);
        promotions.Property(x => x.Id).ValueGeneratedNever();
        promotions.Property(x => x.SubsetHash).HasColumnType("char(64)");
        promotions.HasIndex(x => new { x.ProposalId, x.SubsetHash }).IsUnique();
        promotions.HasIndex(x => new { x.PortfolioId, x.Revision }).IsUnique();
        promotions.HasOne<WatchlistProposal>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.PlanId, x.ProposalId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.PlanId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        var items = builder.Entity<WatchlistPromotionItem>();
        items.ToTable("WatchlistPromotionItems", "portfolio").HasKey(x => new { x.PortfolioId, x.PlanId, x.Ticker });
        items.Property(x => x.Ticker).HasMaxLength(30);
        items.HasOne<WatchlistPromotion>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.PlanId, x.PromotionId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.PlanId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        items.HasOne<PortfolioPlanSelection>().WithOne().HasForeignKey<WatchlistPromotionItem>(x => new { x.PortfolioId, x.PlanId, x.Ticker })
            .OnDelete(DeleteBehavior.NoAction);
        foreach (var entity in new[] { proposals.Metadata, promotions.Metadata, items.Metadata })
            foreach (var property in entity.GetProperties())
                property.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
