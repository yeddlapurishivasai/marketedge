using System.Globalization;
using System.Text;
using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal sealed record TelegramWatchlistPlan(string Ticker, decimal Trigger, decimal MaxEntry, decimal Stop,
    int MaxQuantity, DateOnly FirstSession, DateOnly LastSession, string Status);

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

    internal static string WatchlistPlans(IReadOnlyList<TelegramWatchlistPlan> plans, string currency)
    {
        if (plans.Count == 0) return "Saved stock plans: none.";
        var text = new StringBuilder(FormattableString.Invariant($"Saved stock plans ({plans.Count}; prices in {currency}; not orders):"));
        foreach (var plan in plans)
        {
            var costCeiling = plan.MaxQuantity * (plan.MaxEntry + PortfolioStopRisk.FeePerShare(plan.MaxEntry));
            var riskCeiling = PortfolioStopRisk.Amount(costCeiling, plan.MaxQuantity, plan.Stop);
            text.Append('\n').Append(plan.Ticker).Append(": entry ").Append(Number(plan.Trigger)).Append('-')
                .Append(Number(plan.MaxEntry)).Append("; SL ").Append(Number(plan.Stop))
                .Append("; qty <= ").Append(plan.MaxQuantity.ToString(CultureInfo.InvariantCulture))
                .Append("; risk at cap ").Append(Money(riskCeiling, currency))
                .Append("; valid ").Append(plan.FirstSession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Append(" to ").Append(plan.LastSession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Append("; status ").Append(plan.Status).Append('.');
        }
        text.Append("\nEntry requires an in-band completed candle. Actual size is capped by cash and risk rules; SL risk is estimated, not a guaranteed loss cap.");
        return text.ToString();
    }

    internal static string PaperRun(PaperPortfolio book, SwingRunResult run, IReadOnlyList<PortfolioPosition> positions,
        decimal cash)
    {
        var text = new StringBuilder(FormattableString.Invariant($"Paper Swing run {run.Session:yyyy-MM-dd} | {run.Slot}"));
        text.Append("\nRun: ").Append(run.RunId.ToString("D"));
        if (run.WindowStart is { } candle) text.Append("\nCompleted candle ending: ").Append(Time(candle, book.Market));
        var byId = positions.ToDictionary(p => p.Id);
        foreach (var (kind, label) in new[] { ("entry", "Entries"), ("exit", "Exits"), ("stop_move", "SL updates") })
        {
            var actions = run.Actions.Where(a => a.Kind == kind).ToArray();
            text.Append('\n').Append(label).Append(" (").Append(actions.Length.ToString(CultureInfo.InvariantCulture)).Append("):");
            if (actions.Length == 0) text.Append(" none");
            foreach (var action in actions)
            {
                var position = action.PositionId is { } id ? byId.GetValueOrDefault(id) : null;
                text.Append('\n').Append(action.Ticker ?? "ticker unavailable").Append(": ");
                if (kind == "stop_move")
                    text.Append("SL ").Append(Optional(action.PreviousStop)).Append(" -> ").Append(Optional(action.Stop))
                        .Append("; mark ").Append(Optional(action.Price));
                else
                {
                    text.Append(action.Quantity?.ToString(CultureInfo.InvariantCulture) ?? "qty unavailable")
                        .Append(" @ ").Append(Optional(action.Price));
                    if (kind == "entry") text.Append("; initial SL ").Append(Optional(action.Stop));
                    else
                    {
                        text.Append("; SL was ").Append(Optional(position?.CurrentStop))
                            .Append("; realized P&L ").Append(Optional(action.RealizedPnl));
                    }
                }
                text.Append("; ").Append(Reason(action.Reason)).Append('.');
            }
        }
        var closed = run.Actions.Where(a => a.Kind == "watchlist").ToArray();
        if (closed.Length != 0)
        {
            text.Append("\nWatchlist changes:");
            foreach (var action in closed)
                text.Append('\n').Append(action.Ticker ?? "ticker unavailable").Append(": ").Append(Reason(action.Reason)).Append('.');
        }
        var skipped = run.Actions.Where(a => a.Kind == "skip" && a.Reason != "hold").ToArray();
        if (skipped.Length != 0)
        {
            text.Append("\nSkipped/blocked:");
            foreach (var action in skipped)
                text.Append('\n').Append(action.Ticker ?? "Portfolio").Append(": ").Append(Reason(action.Reason)).Append('.');
        }
        var open = positions.Where(p => p.Status == "open").OrderBy(p => p.Ticker, StringComparer.Ordinal).ToArray();
        text.Append("\nCurrent positions after run (").Append(open.Length.ToString(CultureInfo.InvariantCulture)).Append("):");
        if (open.Length == 0) text.Append(" none");
        foreach (var position in open)
        {
            text.Append('\n').Append(position.Ticker).Append(": ").Append(position.Direction)
                .Append(' ').Append(position.Quantity.ToString(CultureInfo.InvariantCulture))
                .Append("; entry ").Append(Number(position.Entry)).Append("; mark ").Append(Optional(position.LastPrice))
                .Append("; SL ").Append(position.Origin == "swing" ? Number(position.CurrentStop) : "not Swing-managed")
                .Append("; unrealized P&L ").Append(Optional(position.UnrealizedPnl))
                .Append("; risk ").Append(position.OpenRiskAmount is { } risk ? Money(risk, book.Currency) : "unbounded/undefined");
            if (position.ContractMultiplier != 1)
                text.Append("; multiplier ").Append(position.ContractMultiplier.ToString(CultureInfo.InvariantCulture));
            if (position.MarkAt is { } mark)
            {
                text.Append("; mark at ").Append(Time(mark, book.Market));
                if (run.WindowStart is { } window && mark != window) text.Append(" (not refreshed this run)");
            }
            else text.Append("; mark timestamp unavailable");
            text.Append('.');
        }
        decimal? equity = open.Any(p => p.MarketValue is null) ? null : cash + open.Sum(p => p.MarketValue!.Value);
        var definedRisk = open.Sum(p => p.OpenRiskAmount ?? 0m);
        var undefined = open.Count(p => p.OpenRiskAmount is null);
        decimal? unrealized = open.Any(p => p.UnrealizedPnl is null) ? null : open.Sum(p => p.UnrealizedPnl);
        var exits = run.Actions.Where(a => a.Kind == "exit").ToArray();
        decimal? realized = exits.Any(a => a.RealizedPnl is null) ? null : exits.Sum(a => a.RealizedPnl) ?? 0m;
        text.Append("\nCash: ").Append(Money(cash, book.Currency)).Append("; equity at last recorded marks: ")
            .Append(equity is { } total ? Money(total, book.Currency) : "unavailable");
        text.Append("\nUnrealized P&L: ").Append(Optional(unrealized))
            .Append("; realized P&L this run: ").Append(Optional(realized)).Append(" (").Append(book.Currency).Append(')');
        text.Append("\nTotal defined open risk: ").Append(Money(definedRisk, book.Currency));
        if (undefined == 0 && equity is > 0)
            text.Append(" (").Append(Number(100m * definedRisk / equity.Value)).Append("% of marked equity)");
        else text.Append("; total risk % unavailable");
        if (undefined != 0)
            text.Append("; plus ").Append(undefined.ToString(CultureInfo.InvariantCulture)).Append(" unbounded/undefined-risk position(s)");
        text.Append("\nRisk = loss from entry cost to estimated SL proceeds, including fees; non-Swing long positions use reserved capital. Gaps/slippage can exceed estimates. PAPER only.");
        return text.ToString();
    }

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
                if (char.IsHighSurrogate(text[start + length - 1]) && char.IsLowSurrogate(text[start + length])) length--;
            }
            chunks.Add(text.Substring(start, length));
            start += length;
        }
        return chunks.Select((chunk, i) => FormattableString.Invariant($"{repeatedHeader} (part {i + 1}/{chunks.Count})\n") + chunk).ToArray();
    }
}
