using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MarketEdge.Api.Data;

public static class PortfolioModelConfiguration
{
    internal const string LegacyEntryFlag = "LegacyEntryFlag";

    public static void ConfigurePortfolios(this ModelBuilder builder)
    {
        builder.ConfigureWatchlistProposals();
        builder.ConfigureTelegramOutbox();
        builder.Entity<ScalpConfiguration>().HasOne<PortfolioAutomation>().WithOne()
            .HasForeignKey<ScalpConfiguration>(x => x.PortfolioId);
        builder.Entity<ScalpRun>();
        MarketEdge.Portfolios.Worker.Execution.ExecutionLedger.MapOrders(builder);
        builder.Entity<ScalpTape>();
        builder.Entity<ScalpReview>();
        builder.Entity<ScalpMessage>();
        builder.Entity<ScalpRequest>();
        builder.Entity<PortfolioModel>().ToTable("Models", "portfolio");
        builder.Entity<PortfolioBot>().ToTable("SharedBots", "portfolio");
        builder.Entity<PortfolioDestination>().ToTable("Destinations", "portfolio");
        builder.Entity<PortfolioAutomation>().ToTable("Automation", "portfolio");
        var subscriptions = builder.Entity<PortfolioSubscription>().ToTable("Subscriptions", "portfolio");
        subscriptions.HasKey(s => new { s.PortfolioId, s.DestinationId });
        subscriptions.HasOne<PortfolioAutomation>().WithMany().HasForeignKey(s => s.PortfolioId);
        builder.Entity<PortfolioWorkerJob>().ToTable("WorkerJobs", "portfolio");
        builder.Entity<PortfolioHeartbeat>().ToTable("WorkerHeartbeat", "portfolio").Property(h => h.Id).ValueGeneratedNever();
        builder.Entity<PortfolioNotificationPart>().ToTable("NotificationParts", "portfolio");
        // The old schema requires a bit on insert and requires it to be false when archived.
        builder.Entity<PaperPortfolio>().ToTable("Portfolios", "portfolio")
            .Property<bool>(LegacyEntryFlag).HasColumnName("Enabled");
        builder.Entity<PortfolioProfile>().ToTable("Profiles", "portfolio").HasKey(x => new { x.PortfolioId, x.Version });
        builder.Entity<PortfolioGrant>().ToTable("Grants", "portfolio").HasKey(x => new { x.PortfolioId, x.PrincipalId });
        builder.Entity<PortfolioExchangeSession>().ToTable("OpeningCandles", "portfolio").HasKey(x => new { x.Market, x.Date });
        builder.Entity<PortfolioExchangeSession>().Property(x => x.CandleClose).HasPrecision(19, 6);
        builder.Entity<SwingSchedule>().ToTable("SwingSchedules", "portfolio").HasKey(x => x.PortfolioId);
        builder.Entity<SwingScheduleJob>().ToTable("SwingScheduleJobs", "portfolio");
        builder.Entity<PortfolioPlan>().ToTable("Plans", "portfolio");
        builder.Entity<PortfolioPlanSelection>().ToTable("PlanSelections", "portfolio")
            .HasKey(x => new { x.PortfolioId, x.PlanId, x.Ticker });
        var theses = builder.Entity<SwingEntryThesis>();
        theses.ToTable("SwingEntryTheses", "portfolio").HasKey(x => new { x.PortfolioId, x.PlanId, x.Ticker });
        theses.Property(x => x.Ticker).HasMaxLength(30);
        theses.Property(x => x.Setup).HasMaxLength(PortfolioEntryThesis.FieldLimit);
        theses.Property(x => x.Confirmation).HasMaxLength(PortfolioEntryThesis.FieldLimit);
        theses.Property(x => x.Invalidation).HasMaxLength(PortfolioEntryThesis.FieldLimit);
        theses.Property(x => x.PriorityRationale).HasMaxLength(PortfolioEntryThesis.FieldLimit);
        theses.Property(x => x.ReplacementReason).HasMaxLength(PortfolioReplacement.ReasonLimit);
        theses.HasOne<PortfolioPlanSelection>().WithOne().HasForeignKey<SwingEntryThesis>(x => new { x.PortfolioId, x.PlanId, x.Ticker })
            .OnDelete(DeleteBehavior.NoAction);
        theses.HasOne<PortfolioWatchItem>().WithMany().HasForeignKey(x => x.WatchItemId).OnDelete(DeleteBehavior.NoAction);
        theses.Property(x => x.ReplacementPositionId).HasColumnName("ReplacePositionId");
        theses.HasOne<PortfolioPosition>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.ReplacementPositionId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        theses.HasOne<PortfolioPosition>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.FilledPositionId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        theses.HasIndex(x => new { x.PortfolioId, x.FilledPositionId }).IsUnique().HasFilter("[FilledPositionId] IS NOT NULL");
        theses.Property(x => x.FilledPositionId).IsConcurrencyToken();
        foreach (var column in theses.Metadata.GetProperties().Where(p => p.Name != nameof(SwingEntryThesis.FilledPositionId)))
            column.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        builder.Entity<PortfolioWatchItem>().ToTable("WatchlistItems", "portfolio");
        var reviews = builder.Entity<WatchlistReviewRun>();
        reviews.ToTable("WatchlistReviewRuns", "portfolio").HasKey(x => x.Id);
        reviews.Property(x => x.Id).ValueGeneratedNever();
        reviews.Property(x => x.SnapshotId).HasColumnType("varchar(64)");
        reviews.Property(x => x.RequestHash).HasColumnType("varchar(64)");
        reviews.HasOne<PortfolioPlan>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.PlanId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        foreach (var column in reviews.Metadata.GetProperties())
            column.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        builder.Entity<PortfolioWatchItem>().Property(x => x.ReviewState).HasMaxLength(24).IsUnicode(false);
        builder.Entity<PortfolioWatchItem>().Property(x => x.ReviewReason).HasMaxLength(400);
        builder.Entity<PortfolioPosition>().ToTable("Positions", "portfolio");
        builder.Entity<PortfolioCashEntry>().ToTable("CashLedger", "portfolio");
        builder.Entity<PortfolioActivity>().ToTable("Activity", "portfolio");
        var budgets = builder.Entity<WatchlistBudgetReservation>();
        budgets.ToTable("WatchlistBudgetReservations", "portfolio").HasKey(x => new { x.PortfolioId, x.TargetSession });
        budgets.Property(x => x.SnapshotId).HasColumnType("varchar(128)");
        budgets.HasOne<PaperPortfolio>().WithMany().HasForeignKey(x => x.PortfolioId).OnDelete(DeleteBehavior.NoAction);
        var tickets = builder.Entity<WatchlistPreviewTestTicket>();
        tickets.ToTable("WatchlistPreviewTestTickets", "portfolio").HasKey(x => x.Id);
        tickets.Property(x => x.Id).ValueGeneratedNever();
        tickets.Property(x => x.SnapshotId).HasColumnType("varchar(64)");
        tickets.HasIndex(x => new { x.PortfolioId, x.TargetSession, x.Slot }).IsUnique();
        tickets.HasOne<PortfolioPlan>().WithMany().HasForeignKey(x => new { x.PortfolioId, x.AcceptedPlanId })
            .HasPrincipalKey(x => new { x.PortfolioId, x.Id }).OnDelete(DeleteBehavior.NoAction);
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
