using System.Text.Json;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class TelegramSettingsService
{
    public async Task<TelegramWatchlistSent> SendWatchlistAsync(PortfolioActor actor, Guid id, TelegramWatchlistRequest request,
        IConfiguration config, ITelegramTopicTestSender sender, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.ProposalId == Guid.Empty || request.PlanId == Guid.Empty ||
            (request.PlanId.HasValue != (request.RunStatus != null)) ||
            request.RunSummary != null && request.RunStatus == null ||
            request.RunStatus != null && (request.ProposalId.HasValue || request.RunStatus is not
                ("no_new_picks" or "updated" or "published" or "already_published" or "reviewed"))) throw Invalid("Invalid send request.");
        var row = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == actor.TenantId, ct);
        if (row is null || AzureSwingBinding.For(config, row)?.ChatPlanner != actor.PrincipalId) throw Missing();
        var owner = new PortfolioActor(row.TenantId, row.OwnerId);
        var key = request.RequestId.ToString("D");
        async Task<(TelegramOwnerBot Bot, TelegramPortfolioTopic Topic)> LockDestination()
        {
            var bot = await LockBotAsync(owner, ct);
            var topic = await Topics(owner).AsNoTracking().SingleOrDefaultAsync(t => t.PortfolioId == id, ct);
            if (bot is null || topic?.ChatId is not < 0 || topic.MessageThreadId is not > 1 ||
                (bot.LinkedSenderId != null ? !topic.Enabled || bot.GroupId != topic.ChatId : topic.Enabled))
                throw new PortfolioError(409, "Test and save an outbound destination in portfolio Settings first.");
            return (bot, topic);
        }

        int botVersion, routeVersion;
        // Admit once before external I/O. An ambiguous send is never retried with the same request ID.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var route = await LockDestination();
            (botVersion, routeVersion) = (route.Bot.BotVersion, route.Topic.RouteVersion);
            var attempts = db.Set<PortfolioActivity>().Where(a => a.PortfolioId == id && a.Kind == "telegram_watchlist_attempt");
            if (await attempts.AnyAsync(a => a.Detail == key, ct)) throw new PortfolioError(409, "Send already attempted.");
            var now = clock.GetUtcNow();
            if (request.RunStatus==null && await attempts.AnyAsync(a => a.At > now.AddSeconds(-5), ct)) throw new PortfolioError(429, "Wait before requesting another send.");
            db.Add(new PortfolioActivity(Guid.NewGuid(), id, actor.PrincipalId, "telegram_watchlist_attempt", key, now));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        db.ChangeTracker.Clear();
        await using var sendTx = await db.Database.BeginTransactionAsync(ct);
        var (bot, topic) = await LockDestination();
        if (bot.BotVersion != botVersion || topic.RouteVersion != routeVersion) throw Changed();
        // Keep this binding fixed until Telegram answers the single bounded request.
        var book = await db.Set<PaperPortfolio>()
            .FromSqlInterpolated($"SELECT * FROM [portfolio].[Portfolios] WITH (UPDLOCK,HOLDLOCK) WHERE Id={id} AND TenantId={actor.TenantId}")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (book is null || AzureSwingBinding.For(config, book)?.ChatPlanner != actor.PrincipalId) throw Missing();
        var at = clock.GetUtcNow();
        var plan = await db.Set<PortfolioPlan>().AsNoTracking().SingleOrDefaultAsync(p => p.PortfolioId == id && p.Active
            && p.ProfileVersion == book.ProfileVersion && db.Set<PortfolioExchangeSession>().Any(s =>
                s.Market == book.Market && s.Date == p.TargetSession && s.VerifiedAt <= at && s.Close > at), ct)
            ?? throw new PortfolioError(409, "There is no current accepted watchlist for a verified session.");
        if (request.PlanId is { } expected && plan.Id != expected)
            throw new PortfolioError(409, "The accepted plan changed before notification.");
        WatchlistReviewResult? reviewResult = null;
        if (request.RunStatus == "reviewed")
        {
            var review = await db.Set<WatchlistReviewRun>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.Id == request.RequestId && r.PortfolioId == id && r.PrincipalId == actor.PrincipalId
                && r.PlanId == plan.Id && r.TargetSession == plan.TargetSession, ct)
                ?? throw new PortfolioError(409, "The committed nightly review could not be verified.");
            reviewResult = JsonSerializer.Deserialize<WatchlistReviewResult>(review.ResultJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("Invalid stored nightly review receipt.");
        }
        var runSummary = request.RunStatus == "reviewed" ? reviewResult?.RunSummary : request.RunSummary;
        var runSummaryText = request.RunStatus == null ? null : FormatWatchlistRunSummary(runSummary);
        if (runSummary is { SelectedTickers.Count: > 0 } summary)
        {
            var saved = (await db.Set<PortfolioPlanSelection>().AsNoTracking()
                .Where(s => s.PortfolioId == id && s.PlanId == plan.Id)
                .Select(s => s.Ticker).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);
            if (summary.SelectedTickers.Any(t => !saved.Contains(t)))
                throw new PortfolioError(409, "Reported selections do not belong to the accepted watchlist.");
        }
        string[] tickers;
        if (request.ProposalId is { } proposalId)
        {
            var proposal = await db.Set<WatchlistProposal>().AsNoTracking().SingleOrDefaultAsync(p =>
                p.PortfolioId == id && p.PlanId == plan.Id && p.Id == proposalId && p.PlannerId == actor.PrincipalId
                && p.BaseRevision == book.Revision && p.TargetSession == plan.TargetSession && p.SavedAt <= at && p.ValidUntil > at, ct)
                ?? throw new PortfolioError(409, "This preview is missing or stale.");
            var picks = JsonSerializer.Deserialize<SavedWatchPick[]>(proposal.PicksJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new PortfolioError(409, "The preview is not usable.");
            tickers = picks.Select(p => p.Pick.Ticker ?? "").ToArray();
        }
        else
        {
            tickers = await db.Set<PortfolioWatchItem>().Where(w => w.PortfolioId == id && w.Status == "active"
                && w.FirstSession <= plan.TargetSession && w.LastSession >= plan.TargetSession)
                .OrderBy(w => w.ReviewPriority ?? w.Rank).ThenBy(w => w.Ticker).Select(w => w.Ticker).Take(101).ToArrayAsync(ct);
        }
        if (tickers.Length > 100 || tickers.Any(t => t.Length is 0 or > 30 || t.Any(c =>
            !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '&' or '_'))))
            throw new PortfolioError(409, "Invalid watchlist symbols.");
        var text = TelegramPortfolioMessages.Watchlist(book.Market, plan.TargetSession, tickers, request.ProposalId.HasValue);
        if (runSummaryText != null) text += "\n\n" + runSummaryText;
        if (reviewResult != null)
        {
            if (reviewResult.ReviewedTickers is { } reviewed)
                text += $"\n\n**Chart-reviewed new finalists ({reviewed.Count})**\n"
                    + TelegramPortfolioMessages.RankedSymbols(reviewed);
            text += "\n\n**Nightly review**\n" + PortfolioService.ReviewSummary(reviewResult)
                + "\n\n**Priority**\n" + TelegramPortfolioMessages.RankedSymbols(reviewResult.Priority)
                + "\n\n**Waiting for retest (do not chase)**\n" + TelegramPortfolioMessages.RankedSymbols(reviewResult.Waiting)
                + "\n\n**Suspended**\n" + TelegramPortfolioMessages.RankedSymbols(reviewResult.Suspended)
                + "\n\n**Retired**\n" + TelegramPortfolioMessages.RankedSymbols(reviewResult.Retired)
                + "\n\n**Review unavailable (entry blocked)**\n" + TelegramPortfolioMessages.RankedSymbols(reviewResult.Unavailable);
        }
        if (request.RunStatus != null)
        {
            var selected = runSummary?.SelectedTickers ?? Array.Empty<string>();
            var plans = await db.Set<PortfolioWatchItem>().AsNoTracking()
                .Where(w => w.PortfolioId == id && ((w.Status == "active"
                    && w.FirstSession <= plan.TargetSession && w.LastSession >= plan.TargetSession)
                    || (w.PlanId == plan.Id && selected.Contains(w.Ticker))))
                .OrderBy(w => w.ReviewPriority ?? w.Rank).ThenBy(w => w.Ticker)
                .Select(w => new TelegramWatchlistPlan(w.Ticker, w.Trigger, w.MaxEntry, w.Stop, w.MaxQuantity,
                    w.FirstSession, w.LastSession, w.ReviewState == "unreviewed" ? w.Status : w.ReviewState)).ToArrayAsync(ct);
            text += "\n\n" + TelegramPortfolioMessages.WatchlistPlans(plans, book.Currency);
        }
        if (request.RunStatus is { } outcome)
            text += outcome switch {
                "no_new_picks" => "\n\n**Watchlist run complete**\nNo new picks.",
                "updated" => "\n\n**Watchlist run complete**\nNew picks added.",
                "published" => "\n\n**Watchlist run complete**\nPlan published.",
                "reviewed" => "\n\n**Nightly review complete**\nPriority is not a buy order; fresh entry-band, cash and risk checks still apply.",
                _ => "\n\n**Watchlist run complete**\nExisting plan retained."
            };
        var token = cipher.Unprotect(bot);
        var header = FormattableString.Invariant($"**[{(book.Market == "india" ? "India" : "US")} Swing] Watchlist {plan.TargetSession:yyyy-MM-dd}**");
        foreach (var part in TelegramPortfolioMessages.Split(text, TelegramPortfolioMessages.TelegramLimit, header))
            await sender.SendFormattedAsync(token, topic.ChatId!.Value, topic.MessageThreadId!.Value,
                TelegramMessageFormatting.Render(part), ct);
        db.Add(new PortfolioActivity(Guid.NewGuid(), id, actor.PrincipalId, "telegram_watchlist_sent", key, clock.GetUtcNow()));
        await db.SaveChangesAsync(ct);
        await sendTx.CommitAsync(ct);
        return new(id, request.RequestId, book.Market, plan.TargetSession, tickers.Length, request.ProposalId.HasValue ? "preview" : "current");
    }

    internal static string FormatWatchlistRunSummary(TelegramWatchlistRunSummary? summary)
    {
        if (summary is null)
            return "**Run summary**\nCounts unavailable for this run.\n\n**AI-shortlisted finalists**\nUnavailable."
                + "\n\n**Selected for watchlist**\nSee current watchlist above.";
        var shortlisted = PortfolioService.ValidateFinalistTickers(summary.ShortlistedTickers);
        var selected = PortfolioService.ValidateFinalistTickers(summary.SelectedTickers);
        if (summary.ScreenedCount is not { } screened || screened < shortlisted.Count || !selected.IsSubsetOf(shortlisted))
            throw Invalid("Invalid watchlist run counts or selection.");
        return FormattableString.Invariant($"**Run summary**\nLooked at: {screened}\nShortlisted: {shortlisted.Count}\nSelected: {selected.Count}")
            + "\n\n**AI-shortlisted finalists**\n" + TelegramPortfolioMessages.RankedSymbols(summary.ShortlistedTickers)
            + "\n\n**Selected for watchlist this run**\n" + TelegramPortfolioMessages.RankedSymbols(summary.SelectedTickers);
    }
}
