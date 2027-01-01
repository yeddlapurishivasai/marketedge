using System.Globalization;
using System.Text;
using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal sealed record TelegramWatchlistPlan(string Ticker, decimal Trigger, decimal MaxEntry, decimal Stop,
    int MaxQuantity, DateOnly? FirstSession, DateOnly? LastSession, string Status);

internal static class TelegramPortfolioMessages
{
    internal const int TelegramLimit = 4096;
    internal const int OutboxLimit = 1600;

    private static string Number(decimal value) => value.ToString("0.00####", CultureInfo.InvariantCulture);
    private static string Money(decimal value, string currency) => currency + " " + Number(value);
    private static string Optional(decimal? value) => value is { } amount ? Number(amount) : "unavailable";
    private static string Reason(string reason) => reason switch
    {
        "within_entry_band" => "entry band met",
        "stop_exit" => "SL hit",
        "protect_profit" => "profit protection",
        "risk_off_exit" => "risk-off exit",
        "user_close" => "owner-requested close",
        "rotation_exit" => "replacement exit",
        "rotation_entry" => "replacement entry",
        "outside_entry_band" => "outside planned entry band",
        "awaiting_first_full_candle" => "waiting for first full candle after selection",
        "no_fresh_holding_mark" => "no fresh holding candle",
        "no_fresh_entry_mark" => "no fresh entry candle",
        _ => reason
    };
    private static string Time(DateTimeOffset at, string market)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(market == "india" ? "Asia/Kolkata" : "America/New_York");
        return TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
    }

    internal static string RankedSymbols(IReadOnlyList<string> tickers) => tickers.Count == 0 ? "None." :
        string.Join("\n", tickers.Select((ticker, i) => FormattableString.Invariant($"{i + 1}. {ticker}")));

    internal static string Watchlist(string market, DateOnly? session, IReadOnlyList<string> tickers) =>
        FormattableString.Invariant($"**[{(market == "india" ? "India" : "US")} Swing] Current watchlist**")
        + FormattableString.Invariant($"\nSession: {session?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "Next trading day"}\n\n**Stocks ({tickers.Count})**\n")
        + RankedSymbols(tickers);

    internal const string ReviewComplete = "\n\n**Nightly review complete**\nPriority is not a buy order; fresh entry-band, cash and risk checks still apply.";

    internal static string ReviewDetails(WatchlistReviewResult result) =>
        (result.ReviewedTickers is { } reviewed
            ? $"\n\n**Chart-reviewed new finalists ({reviewed.Count})**\n" + RankedSymbols(reviewed) : "")
        + "\n\n**Nightly review**\n" + PortfolioService.ReviewSummary(result)
        + "\n\n**Priority**\n" + RankedSymbols(result.Priority)
        + "\n\n**Waiting for retest (do not chase)**\n" + RankedSymbols(result.Waiting)
        + "\n\n**Suspended**\n" + RankedSymbols(result.Suspended)
        + "\n\n**Retired**\n" + RankedSymbols(result.Retired)
        + "\n\n**Review unavailable (entry blocked)**\n" + RankedSymbols(result.Unavailable);

    internal static string FormatWatchlistRunSummary(TelegramWatchlistRunSummary? summary)
    {
        if (summary is null)
            return "**Run summary**\nCounts unavailable for this run.\n\n**AI-shortlisted finalists**\nUnavailable."
                + "\n\n**Selected for watchlist**\nSee current watchlist above.";
        var shortlisted = PortfolioService.ValidateFinalistTickers(summary.ShortlistedTickers);
        var selected = PortfolioService.ValidateFinalistTickers(summary.SelectedTickers);
        if (summary.ScreenedCount is not { } screened || screened < shortlisted.Count || !selected.IsSubsetOf(shortlisted))
            throw new PortfolioError(400, "Invalid watchlist run counts or selection.");
        return FormattableString.Invariant($"**Run summary**\nLooked at: {screened}\nShortlisted: {shortlisted.Count}\nSelected: {selected.Count}")
            + "\n\n**AI-shortlisted finalists**\n" + RankedSymbols(summary.ShortlistedTickers)
            + "\n\n**Selected for watchlist this run**\n" + RankedSymbols(summary.SelectedTickers);
    }

    internal static string WatchlistPlans(IReadOnlyList<TelegramWatchlistPlan> plans, string currency)
    {
        if (plans.Count == 0) return "**Saved stock plans (0)**\nNone.";
        var text = new StringBuilder(FormattableString.Invariant($"**Saved stock plans ({plans.Count})**\nPrices in {currency}; not orders."));
        foreach (var plan in plans)
        {
            var costCeiling = plan.MaxQuantity * (plan.MaxEntry + PortfolioStopRisk.FeePerShare(plan.MaxEntry));
            var riskCeiling = PortfolioStopRisk.Amount(costCeiling, plan.MaxQuantity, plan.Stop);
            text.Append("\n\n**").Append(plan.Ticker).Append("**\nEntry band: ").Append(Number(plan.Trigger)).Append(" - ")
                .Append(Number(plan.MaxEntry)).Append("\nInitial SL: ").Append(Number(plan.Stop))
                .Append("\nQuantity cap: ").Append(plan.MaxQuantity.ToString(CultureInfo.InvariantCulture))
                .Append("\nRisk at cap: ").Append(Money(riskCeiling, currency))
                .Append("\nValid: ").Append(plan.FirstSession?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "Next trading day")
                .Append(plan.LastSession is { } last ? " to " + last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : " for 10 trading sessions")
                .Append("\nStatus: ").Append(plan.Status);
        }
        text.Append("\n\nEntry requires an in-band completed candle. Actual size is capped by cash and risk rules; SL risk is estimated, not a guaranteed loss cap.");
        return text.ToString();
    }

    internal static string PaperRun(PaperPortfolio book, SwingRunResult run, IReadOnlyList<PortfolioPosition> positions,
        decimal cash)
    {
        var text = new StringBuilder(FormattableString.Invariant($"**Paper Swing run**\nSession: {run.Session:yyyy-MM-dd}\nSlot: {run.Slot}"));
        text.Append("\nRun: ").Append(run.RunId.ToString("D"));
        if (run.WindowStart is { } candle) text.Append("\nCompleted candle ending: ").Append(Time(candle, book.Market));
        var byId = positions.ToDictionary(p => p.Id);
        foreach (var (kind, label) in new[] { ("entry", "Entries"), ("exit", "Exits"), ("stop_move", "SL updates") })
        {
            var actions = run.Actions.Where(a => a.Kind == kind).ToArray();
            text.Append("\n\n**").Append(label).Append(" (").Append(actions.Length.ToString(CultureInfo.InvariantCulture)).Append(")**");
            if (actions.Length == 0) text.Append("\nNone.");
            foreach (var action in actions)
            {
                var position = action.PositionId is { } id ? byId.GetValueOrDefault(id) : null;
                text.Append("\n\n**").Append(action.Ticker ?? "ticker unavailable").Append("**\n");
                if (kind == "stop_move")
                    text.Append("SL ").Append(Optional(action.PreviousStop)).Append(" -> ").Append(Optional(action.Stop))
                        .Append("\nMark: ").Append(Optional(action.Price));
                else
                {
                    text.Append("Quantity: ").Append(action.Quantity?.ToString(CultureInfo.InvariantCulture) ?? "unavailable")
                        .Append("\nPrice: ").Append(Optional(action.Price));
                    if (kind == "entry")
                        text.Append("\nInitial SL: ").Append(Optional(action.Stop))
                            .Append("\nPosition allocation: ").Append(Optional(action.AllocationPct)).Append("% of equity (cap ")
                            .Append(Optional(action.AllocationCapPct)).Append("%)")
                            .Append("\nPlanned loss at initial SL: ").Append(Optional(action.PlannedRiskPct)).Append("% of equity");
                    else
                    {
                        text.Append("\nPrevious SL: ").Append(Optional(position?.CurrentStop))
                            .Append("\nRealized P&L: ").Append(Optional(action.RealizedPnl)).Append(" (").Append(book.Currency).Append(')');
                    }
                }
                text.Append("\nReason: ").Append(Reason(action.Reason));
            }
        }
        var closed = run.Actions.Where(a => a.Kind == "watchlist").ToArray();
        if (closed.Length != 0)
        {
            text.Append("\n\n**Watchlist changes**");
            foreach (var action in closed)
                text.Append("\n\n**").Append(action.Ticker ?? "ticker unavailable").Append("**\n").Append(Reason(action.Reason));
        }
        var skipped = run.Actions.Where(a => a.Kind == "skip" && a.Reason != "hold").ToArray();
        if (skipped.Length != 0)
        {
            text.Append("\n\n**Skipped / blocked**");
            foreach (var action in skipped)
                text.Append("\n\n**").Append(action.Ticker ?? "Portfolio").Append("**\n").Append(Reason(action.Reason));
        }
        var open = positions.Where(p => p.Status == "open").OrderBy(p => p.Ticker, StringComparer.Ordinal).ToArray();
        text.Append("\n\n**Current positions after run (").Append(open.Length.ToString(CultureInfo.InvariantCulture)).Append(")**");
        if (open.Length == 0) text.Append("\nNone.");
        foreach (var position in open)
        {
            text.Append("\n\n**").Append(position.Ticker).Append("**\n").Append(position.Direction)
                .Append(' ').Append(position.Quantity.ToString(CultureInfo.InvariantCulture))
                .Append("\nEntry: ").Append(Number(position.Entry)).Append("\nMark: ").Append(Optional(position.LastPrice))
                .Append("\nSL: ").Append(position.Origin == "swing" ? Number(position.CurrentStop) : "not Swing-managed")
                .Append("\nUnrealized P&L: ").Append(Optional(position.UnrealizedPnl)).Append(" (").Append(book.Currency).Append(')')
                .Append("\nRisk: ").Append(position.OpenRiskAmount is { } risk ? Money(risk, book.Currency) : "unbounded/undefined");
            if (position.ContractMultiplier != 1)
                text.Append("\nMultiplier: ").Append(position.ContractMultiplier.ToString(CultureInfo.InvariantCulture));
            if (position.MarkAt is { } mark)
            {
                text.Append("\nMark at: ").Append(Time(mark, book.Market));
                if (run.WindowStart is { } window && mark != window) text.Append(" (not refreshed this run)");
            }
            else text.Append("\nMark timestamp unavailable");
        }
        decimal? equity = open.Any(p => p.MarketValue is null) ? null : cash + open.Sum(p => p.MarketValue!.Value);
        var definedRisk = open.Sum(p => p.OpenRiskAmount ?? 0m);
        var undefined = open.Count(p => p.OpenRiskAmount is null);
        decimal? unrealized = open.Any(p => p.UnrealizedPnl is null) ? null : open.Sum(p => p.UnrealizedPnl);
        var exits = run.Actions.Where(a => a.Kind == "exit").ToArray();
        decimal? realized = exits.Any(a => a.RealizedPnl is null) ? null : exits.Sum(a => a.RealizedPnl) ?? 0m;
        text.Append("\n\n**Portfolio totals**\nCash: ").Append(Money(cash, book.Currency)).Append("\nEquity at last recorded marks: ")
            .Append(equity is { } total ? Money(total, book.Currency) : "unavailable");
        text.Append("\nUnrealized P&L: ").Append(Optional(unrealized))
            .Append(" (").Append(book.Currency).Append(")\nRealized P&L this run: ").Append(Optional(realized)).Append(" (").Append(book.Currency).Append(')');
        text.Append("\nTotal defined open risk: ").Append(Money(definedRisk, book.Currency));
        if (undefined == 0 && equity is > 0)
            text.Append(" (").Append(Number(100m * definedRisk / equity.Value)).Append("% of marked equity)");
        else text.Append("\nTotal risk % unavailable");
        if (undefined != 0)
            text.Append("\nPlus ").Append(undefined.ToString(CultureInfo.InvariantCulture)).Append(" unbounded/undefined-risk position(s)");
        text.Append("\n\n**PAPER only**\nRisk = loss from entry cost to estimated SL proceeds, including fees; non-Swing long positions use reserved capital. Gaps/slippage can exceed estimates.");
        return text.ToString();
    }

    internal static string PaperDailyDigest(PaperPortfolio book, SwingRunResult run, int completedChecks) =>
        FormattableString.Invariant(
            $"**Paper Swing daily digest**\nSession: {run.Session:yyyy-MM-dd}\nCompleted candle evaluations: {completedChecks}\nNo trade or stop action was required in the final evaluation. See portfolio Activity for per-candle decisions.");

    internal static IReadOnlyList<string> Split(string text, int limit, string repeatedHeader)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("A Telegram message is required.", nameof(text));
        if (text.Length <= limit) return [text];
        var capacity = limit - repeatedHeader.Length - 32;
        if (capacity < 64) throw new ArgumentOutOfRangeException(nameof(limit), "Telegram header leaves no content space.");
        var chunks = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(capacity, text.Length - start);
            if (start + length < text.Length)
            {
                var newline = text.LastIndexOf('\n', start + length - 1, length);
                if (newline >= start + length / 2) length = newline - start + 1;
                var boundary = start + length;
                var bold = false;
                var openedAt = -1;
                for (var i = start; i < boundary; i++)
                {
                    if (i + 1 >= text.Length || text[i] != '*' || text[i + 1] != '*') continue;
                    bold = !bold;
                    if (bold) openedAt = i;
                    else if (i + 2 > boundary) length = i + 2 - start;
                    i++;
                }
                if (bold)
                {
                    if (openedAt == start) throw new ArgumentException("A bold heading exceeds the Telegram part capacity.", nameof(text));
                    length = openedAt - start;
                }
                if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])
                    && char.IsLowSurrogate(text[start + length])) length--;
            }
            chunks.Add(text.Substring(start, length));
            start += length;
        }
        return chunks.Select((chunk, i) => FormattableString.Invariant($"{repeatedHeader} (part {i + 1}/{chunks.Count})\n") + chunk).ToArray();
    }
}
