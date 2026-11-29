using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Data;

public static class PortfolioModelConfiguration
{
    internal const string LegacyEntryFlag = "LegacyEntryFlag";

    public static void ConfigurePortfolios(this ModelBuilder builder)
    {
        // The old schema requires a bit on insert and requires it to be false when archived.
        builder.Entity<PaperPortfolio>().ToTable("Portfolios", "portfolio")
            .Property<bool>(LegacyEntryFlag).HasColumnName("Enabled");
        builder.Entity<PortfolioProfile>().ToTable("Profiles", "portfolio").HasKey(x => new { x.PortfolioId, x.Version });
        builder.Entity<PortfolioGrant>().ToTable("Grants", "portfolio").HasKey(x => new { x.PortfolioId, x.PrincipalId });
        builder.Entity<PortfolioExchangeSession>().ToTable("ExchangeSessions", "portfolio").HasKey(x => new { x.Market, x.Date });
        builder.Entity<PortfolioPlan>().ToTable("Plans", "portfolio");
        builder.Entity<PortfolioPlanSelection>().ToTable("PlanSelections", "portfolio")
            .HasKey(x => new { x.PortfolioId, x.PlanId, x.Ticker });
        builder.Entity<PortfolioWatchItem>().ToTable("WatchlistItems", "portfolio");
        builder.Entity<PortfolioPosition>().ToTable("Positions", "portfolio");
        builder.Entity<PortfolioCashEntry>().ToTable("CashLedger", "portfolio");
        builder.Entity<PortfolioActivity>().ToTable("Activity", "portfolio");
        builder.Entity<PortfolioCommand>().ToTable("Commands", "portfolio");
        builder.Entity<PortfolioTick>().ToTable("Ticks", "portfolio").HasKey(x => new { x.PortfolioId, x.RequestId });
        builder.Entity<PortfolioFill>().ToTable("Fills", "portfolio");
        var marks = builder.Entity<PortfolioPositionMark>();
        marks.ToTable("PositionMarks", "portfolio").HasKey(x => new { x.PortfolioId, x.RequestId });
        marks.HasOne<PortfolioPosition>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.PositionId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        marks.Property(x => x.RequestHash).HasColumnType("char(64)");
        marks.Property(x => x.Price).HasPrecision(19, 6);
        builder.Entity<PortfolioFill>().Property(x => x.RequestHash).HasColumnType("char(64)");
        builder.Entity<PortfolioFill>().HasIndex(x => new { x.PortfolioId, x.RequestId }).IsUnique()
            .HasFilter("[RequestHash] IS NOT NULL");
        builder.Entity<PortfolioPosition>().Property(x => x.Ticker).HasMaxLength(80);
        builder.Entity<PortfolioPosition>().Property(x => x.Origin).HasMaxLength(8);
        builder.Entity<PortfolioPosition>().Property(x => x.Direction).HasMaxLength(5);
        builder.Entity<PortfolioPosition>().Property(x => x.InstrumentType).HasMaxLength(8);

        foreach (var type in new[] { typeof(PortfolioProfile), typeof(PortfolioGrant), typeof(PortfolioPlan),
                     typeof(PortfolioWatchItem), typeof(PortfolioPosition), typeof(PortfolioCashEntry),
                     typeof(PortfolioActivity), typeof(PortfolioCommand), typeof(PortfolioTick), typeof(PortfolioFill) })
        {
            var entity = builder.Entity(type);
            entity.HasOne(typeof(PaperPortfolio)).WithMany().HasForeignKey("PortfolioId").OnDelete(DeleteBehavior.NoAction);
            foreach (var property in entity.Metadata.GetProperties()
                         .Where(property => (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(decimal)))
                entity.Property(property.Name).HasPrecision(19, 6);
        }
        // Settlement records must fit exit price × quantity × multiplier, not just the entry reserve.
        builder.Entity<PortfolioPosition>().Property(x => x.RealizedPnl).HasPrecision(28, 6);
        builder.Entity<PortfolioCashEntry>().Property(x => x.Amount).HasPrecision(28, 6);
        builder.Entity<PortfolioPlan>().HasOne<PortfolioProfile>().WithMany()
            .HasForeignKey(x => new { x.PortfolioId, Version = x.ProfileVersion }).OnDelete(DeleteBehavior.NoAction);
        builder.Entity<PortfolioWatchItem>().HasOne<PortfolioPlan>().WithMany()
            .HasForeignKey(x => new { x.PortfolioId, x.PlanId }).HasPrincipalKey(x => new { x.PortfolioId, x.Id })
            .OnDelete(DeleteBehavior.NoAction);
        builder.Entity<PortfolioPlanSelection>().HasOne<PortfolioPlan>().WithMany()
            .HasForeignKey(x => new { x.PortfolioId, x.PlanId }).HasPrincipalKey(x => new { x.PortfolioId, x.Id })
            .OnDelete(DeleteBehavior.NoAction);
        foreach (var column in new[] { nameof(PortfolioPlanSelection.Confidence), nameof(PortfolioPlanSelection.Stop),
                     nameof(PortfolioPlanSelection.Trigger), nameof(PortfolioPlanSelection.MaxEntry) })
            builder.Entity<PortfolioPlanSelection>().Property(column).HasPrecision(19, 6);
        builder.Entity<PortfolioPosition>().HasOne<PortfolioWatchItem>().WithMany()
            .HasForeignKey(x => x.WatchItemId).OnDelete(DeleteBehavior.NoAction);
        builder.Entity<PortfolioCommand>().HasOne<PortfolioPosition>().WithMany()
            .HasForeignKey(x => new { x.PortfolioId, x.PositionId }).HasPrincipalKey(x => new { x.PortfolioId, x.Id })
            .OnDelete(DeleteBehavior.NoAction);
        builder.Entity<PortfolioFill>().HasOne<PortfolioPosition>().WithMany()
            .HasForeignKey(x => new { x.PortfolioId, x.PositionId }).HasPrincipalKey(x => new { x.PortfolioId, x.Id })
            .OnDelete(DeleteBehavior.NoAction);
        builder.Entity<PaperPortfolio>().Property(x => x.Revision).IsConcurrencyToken();
    }
}
