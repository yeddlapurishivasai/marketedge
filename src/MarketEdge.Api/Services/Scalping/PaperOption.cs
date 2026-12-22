using System.Globalization;

namespace MarketEdge.Api.Services.Scalping;

internal sealed record Charges(string Schedule, decimal Brokerage, decimal Exchange, decimal Sebi, decimal Gst,
    decimal Stamp, decimal Stt)
{
    public decimal Total => Brokerage + Exchange + Sebi + Gst + Stamp + Stt;

    // Published standard NFO tariffs, not promotional rates or contract-note tax rounding.
    public static Charges? Estimate(string provider, DateOnly day, decimal turnover, bool sell)
    {
        if (day < new DateOnly(2026, 11, 13) || provider is not ("sahi" or "zerodha")) return null;
        static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        var brokerage = provider == "sahi" ? 10m : 20m;
        var exchange = Round(turnover * 0.0003553m);
        var sebi = Round(turnover / 1_000_000m);
        return new($"{provider}-nfo-standard-2026-11", brokerage, exchange, sebi,
            Round((brokerage + exchange + sebi) * 0.18m), sell ? 0 : Round(turnover * 0.00003m),
            sell ? decimal.Round(turnover * 0.0015m, 0, MidpointRounding.AwayFromZero) : 0);
    }
}

internal sealed class PaperOption
{
    public OptionDepth? Buy { get; init; }
    public OptionMinute? EntryMinute { get; init; }
    public OptionMinute? ExitMinute { get; set; }
    public bool ExitAtOpen { get; set; }
    public required int Units { get; init; }
    public required DateOnly Session { get; init; }
    public Charges? EntryFees { get; init; }
    public Charges? ExitFees { get; set; }
    public DateTimeOffset? ExitAt { get; set; }
    public OptionDepth? Sell { get; set; }
    public OptionContract Contract => Buy?.Contract ?? EntryMinute?.Contract
        ?? throw new PortfolioError(409, "Option contract evidence missing.");
    public decimal EntryPrice => Buy?.Ask ?? EntryMinute?.Bar.Open
        ?? throw new PortfolioError(409, "Option entry evidence missing.");
    public decimal? ExitPrice => Sell?.Bid ?? (ExitAtOpen ? ExitMinute?.Bar.Open : ExitMinute?.Bar.Close);
    public decimal Debit => EntryPrice * Units + (EntryFees?.Total ?? 0);
    public decimal? Credit => ExitPrice * Units - (ExitFees?.Total ?? 0);
    public decimal? Gross => (ExitPrice - EntryPrice) * Units;
    public decimal? Net => Gross - EntryFees?.Total - ExitFees?.Total;

    internal static bool Fresh(DateTimeOffset now, DateTimeOffset received, DateTimeOffset? source)
        => received <= now && now - received <= TimeSpan.FromSeconds(3)
            && (source == null || source <= now && now - source <= TimeSpan.FromSeconds(3));

    private static bool Valid(OptionDepth q, DateTimeOffset at) =>
        Fresh(at, q.ReceivedAt, q.ExchangeAt) && q.Ask >= q.Bid && q.Bid > 0 &&
        q.Contract.TickSize > 0 && q.Ask % q.Contract.TickSize == 0 && q.Bid % q.Contract.TickSize == 0;

    public static (PaperOption? Leg, string Detail) Enter(DateOnly session, DateTimeOffset at, decimal spot,
        string side, int lots, decimal available, OptionDepth[] depth)
    {
        var right = side == "CALL" ? "CE" : "PE";
        var quote = depth.Where(q => q.Contract.Right == right && q.Contract.Expiry >= session)
            .OrderBy(q => q.Contract.Expiry).ThenBy(q => Math.Abs(q.Contract.Strike - spot))
            .ThenByDescending(q => q.Contract.Strike).FirstOrDefault();
        if (quote is null || !Valid(quote, at) || quote.Contract.LotSize <= 0 || lots <= 0)
            return (null, "Points only: no fresh executable ATM quote.");
        return Fund(session, lots, available, quote.Contract, quote.Ask, quote.AskUnits, quote, null);
    }

    public static (PaperOption? Leg, string Detail) EnterHistorical(DateOnly session, DateTimeOffset at, string side,
        int lots, decimal available, OptionMinute? minute, string? issue)
    {
        if (issue != null) return (null, $"Points only: {issue}");
        if (minute == null || minute.Bar.Start != at || minute.Bar.Open <= 0 || minute.Bar.Volume <= 0 ||
            minute.Contract.Right != (side == "CALL" ? "CE" : "PE") || minute.Contract.Expiry < session ||
            minute.Contract.LotSize <= 0 || lots <= 0)
            return (null, "Points only: no verified traded ATM option candle for the entry minute.");
        return Fund(session, lots, available, minute.Contract, minute.Bar.Open, minute.Bar.Volume, null, minute);
    }

    private static (PaperOption? Leg, string Detail) Fund(DateOnly session, int lots, decimal available,
        OptionContract contract, decimal price, long quantity, OptionDepth? quote, OptionMinute? minute)
    {
        long units = (long)lots * contract.LotSize;
        if (units > quantity || units > int.MaxValue)
            return (null, minute == null ? "Points only: insufficient ask depth." : "Points only: insufficient option minute volume.");
        var leg = new PaperOption
        {
            Buy = quote, EntryMinute = minute, Units = (int)units, Session = session,
            EntryFees = Charges.Estimate(contract.Provider, session, price * units, false)
        };
        if (leg.Debit > available) return (null, "Points only: insufficient available INR.");
        var basis = minute == null ? "ask" : "estimated 1m open";
        return (leg, FormattableString.Invariant(
            $"{contract.Symbol} {lots} x {contract.LotSize} {basis} {price:0.00}, debit INR {leg.Debit:0.00}"));
    }

    internal OptionDepth? ExitQuote(DateTimeOffset at, IEnumerable<OptionDepth> depth) =>
        depth.FirstOrDefault(q => q.Contract == Contract && Valid(q, at) && q.BidUnits >= Units);

    public bool Settle(DateTimeOffset at, IEnumerable<OptionDepth> depth, OptionMinute? minute = null, bool gap = false)
    {
        if (ExitPrice != null || ExitAt != null && at != ExitAt) return false;
        ExitAt = at;
        if (EntryMinute != null)
        {
            if (minute == null || minute.Contract != Contract || minute.Bar.Start.AddMinutes(1) != at ||
                minute.Bar.Start < EntryMinute.Bar.Start || minute.Bar.Volume < Units ||
                minute.Bar.Open <= 0 || minute.Bar.Close <= 0) return false;
            ExitMinute = minute;
            ExitAtOpen = gap;
        }
        else
        {
            Sell = ExitQuote(at, depth);
            if (Sell == null) return false;
        }
        ExitFees = Charges.Estimate(Contract.Provider, Session, ExitPrice!.Value * Units, true);
        return true;
    }

    public string Settlement()
    {
        if (ExitPrice == null) return EntryMinute != null
            ? $"{Contract.Symbol}: no matching traded option candle at exit; simulated debit reserved."
            : $"{Contract.Symbol}: missing bid; debit reserved pending reconciliation.";
        var net = Net?.ToString("0.00", CultureInfo.InvariantCulture) ?? "unavailable";
        var basis = ExitMinute == null ? "bid" : ExitAtOpen ? "estimated 1m open" : "estimated 1m close";
        return FormattableString.Invariant(
            $"{Contract.Symbol} {basis} {ExitPrice:0.00}, premium {ExitPrice - EntryPrice:+0.00;-0.00;0.00} pts, gross INR {Gross:0.00}, estimated net {net}");
    }

    public ScalpPremium Evidence(bool exit) => new(Contract.Symbol, Contract.Expiry, Contract.Strike, Contract.Right,
        Units, EntryPrice, exit ? ExitPrice : null, EntryMinute == null ? "depth" : exit && !ExitAtOpen ? "1m close" : "1m open");
}
