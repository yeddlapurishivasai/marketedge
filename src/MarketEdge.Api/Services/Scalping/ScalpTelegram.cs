using System.Globalization;
using static System.FormattableString;

namespace MarketEdge.Api.Services.Scalping;

internal static class ScalpTelegram
{
    private static string Signed(decimal value) =>
        value.ToString("+#,##0.00;-#,##0.00;0.00", CultureInfo.InvariantCulture);

    internal static string Format(ScalpEvent e, string market, bool barOnly, Guid? simulationId)
    {
        var india = market == "india";
        var at = TimeZoneInfo.ConvertTime(e.At, PortfolioService.ExchangeZone(market));
        var side = e.Premium == null && e.Side != null ? $" {e.Side}" : "";
        var title = e.Kind switch
        {
            "entry" => $"ENTRY{side}",
            "exit" => $"EXIT{side}",
            "summary" => "SESSION SUMMARY",
            "alert" => "ALERT",
            "recovery" => "FEED RESTORED",
            "review" when e.Decision == "failed" => $"REVIEW FAILED{side}",
            _ => throw new ArgumentException("Unexpected scalping notification.", nameof(e))
        };
        var instrument = india ? "NIFTY 50" : "QQQ";
        var header = simulationId.HasValue
            ? $"**SIMULATION - NOT A LIVE CALL**\n**{instrument} | {title}**"
            : $"**PAPER | {instrument} | {title}**";
        var time = Invariant($"{at:dd MMM yyyy, HH:mm:ss} {(india ? "IST" : "ET")}");
        var basis = !india ? "\n1m bars | Points only" : barOnly ? "\n1m candle estimates" : "";
        var footer = simulationId.HasValue ? $"\n\nRun: {simulationId:N}" : "";
        var body = e.Kind is "alert" or "review" ? e.Detail.Replace("**", "") : e.Message;
        return $"{header}\n{time}{basis}\n\n{body}{footer}";
    }

    private static string Contract(string action, string side, PaperOption leg)
    {
        var contract = leg.Contract;
        var lots = leg.Units / contract.LotSize;
        return Invariant($"**{action} NIFTY {contract.Strike:0.##} {contract.Right} ({side})**")
            + Invariant($"\nExpiry: {contract.Expiry:dd MMM yyyy}\nQty: {leg.Units} units ({lots} {(lots == 1 ? "lot" : "lots")})")
            + $"\nSymbol: {contract.Symbol.Replace("**", "")}";
    }

    private static string Levels(string market, ScalpPosition position)
    {
        string Level(decimal price) =>
            Invariant($"{price:N2} ({Math.Abs(price - position.Entry):N2} pts {(price > position.Entry ? "above" : "below")})");
        var underlying = market == "india" ? "NIFTY" : "QQQ";
        return Invariant($"**{underlying} entry: {position.Entry:N2}**")
            + $"\nSL: {Level(position.Stop)}\nTarget: {Level(position.Target)}";
    }

    private static string Pnl(decimal gross, decimal? net) =>
        $"Gross: INR {Signed(gross)}\n" + (net.HasValue ? $"**Est. net: INR {Signed(net.Value)}**" : "Est. net unavailable");

    internal static string Entry(string market, ScalpPosition position, PaperOption? leg, string? unpriced)
    {
        var lines = new List<string>();
        if (leg != null)
        {
            lines.Add(Contract("BUY", position.Side, leg));
            var basis = leg.EntryMinute == null ? "ask" : "est. 1m open";
            lines.Add(Invariant($"Premium ({basis}): INR {leg.EntryPrice:N2}"));
            lines.Add(Invariant($"Debit: INR {leg.Debit:N2}\n"));
        }
        else if (unpriced != null) lines.Add(unpriced.Replace("**", "") + "\n");

        lines.Add(Levels(market, position));
        lines.Add(position.Source switch
        {
            "breakout" => $"Breakout: {position.Setup}",
            "mean" => position.Setup,
            _ => $"Pullback: {position.Setup}"
        });
        return string.Join('\n', lines);
    }

    internal static string Exit(ScalpSession session, ScalpPosition position, PaperOption? leg, decimal price,
        ClosedScalp trade, string mode)
    {
        var lines = new List<string>();
        if (leg != null)
        {
            lines.Add(Contract("SELL", position.Side, leg));
            lines.Add(Invariant($"Entry premium: INR {leg.EntryPrice:N2}"));
            if (leg.ExitPrice is { } exit && leg.Gross is { } gross)
            {
                var basis = leg.ExitMinute == null ? "bid" : leg.ExitAtOpen ? "est. 1m open" : "est. 1m close";
                lines.Add(Invariant($"Exit premium ({basis}): INR {exit:N2}"));
                lines.Add($"Premium change: {Signed(exit - leg.EntryPrice)} pts");
                lines.Add(Pnl(gross, leg.Net));
            }
            else lines.Add("**Exit premium unavailable**\nDebit reserved pending reconciliation.");
            lines.Add("");
        }
        else if (session.Market == "india") lines.Add("Points only: no option position.\n");

        var reason = trade.Reason switch
        {
            "daily_profit" => "Daily profit limit",
            "daily_loss" => "Daily loss limit",
            "stop" => "Stop loss",
            "target" => "Target reached",
            "square_off" => "Square-off",
            "manual_stop" => "Stopped by owner",
            _ => trade.Reason
        };
        lines.Add(Levels(session.Market, position));
        lines.Add(Invariant($"**{(session.Market == "india" ? "NIFTY" : "QQQ")} exit: {price:N2}**"));
        lines.Add($"Reason: {reason} ({mode})");
        lines.Add($"Trade: {Signed(trade.Points)} pts | Day: {Signed(session.Points)} pts");
        return string.Join('\n', lines);
    }

    internal static string Summary(ScalpSession session, int setups, int blocked, string reviews)
    {
        var lines = new List<string>
        {
            $"**Day: {Signed(session.Points)} pts**",
            Invariant($"Scans: {session.ScanCount ?? 0} | Setups: {setups} | Ineligible: {blocked}"),
            Invariant($"Entries: {session.Entries}"),
            reviews
        };
        if (session.StopRequestedAt != null) lines.Add("Stopped by owner. Monitoring ended for today.");
        if (session.SpotGapWhileOpen) lines.Add("**Spot monitoring gap during an open trade. Verify the interval.**");
        if (session.Cash is { } cash)
        {
            lines.Add("");
            lines.Add(Invariant($"**Options priced: {session.Priced}/{session.Entries}** | Unsettled: {session.Unsettled}"));
            if (session.Gross is { } gross)
            {
                if (session.Priced < session.Entries) lines.Add("Partial P&L: priced exits only");
                lines.Add(Pnl(gross, session.Net));
            }
            lines.Add(Invariant($"Cash: INR {cash:N2}"));
        }
        return string.Join('\n', lines);
    }
}
