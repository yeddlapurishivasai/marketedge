namespace MarketEdge.Api.Services;

// All inputs and charges in INR for one lot. Estimate each two-order fill separately;
// the broker's actual contract-note rounding can aggregate other trades.
internal sealed class SpreadCosts
{
    // https://zerodha.com/charges/ — standard resident retail index options.
    private static readonly DateOnly Reviewed = new(2026, 12, 15);
    private static readonly DateOnly ValidThrough = new(2027, 3, 31);
    private readonly decimal exchangeRate;
    private readonly decimal? allIn;
    internal string Version { get; }

    private SpreadCosts(string index, decimal? perLeg, DateOnly asOf)
    {
        // Includes NSE IPFT (₹0.01/crore). No corresponding BSE levy on the schedule.
        exchangeRate = index == "NIFTY50" ? 0.0003553m + 0.000000001m : 0.000325m;
        allIn = perLeg * 2;
        Version = FormattableString.Invariant($"{(allIn.HasValue ? "override" : "Zerodha retail")} {asOf:yyyy-MM-dd}");
    }

    internal static SpreadCosts? Resolve(string index, DateOnly today, DateOnly expiry, OptionsSettings settings)
    {
        if (index is not ("NIFTY50" or "SENSEX") || expiry < today) return null;
        if (settings.CostPerLeg != null || settings.CostOverrideAsOf != null)
        {
            if (settings.CostPerLeg is not { } fee || fee is <= 0 or > 1_000_000 || fee != Paise(fee)
                || settings.CostOverrideAsOf is not { } date || today.DayNumber - date.DayNumber is < 0 or > 30)
                return null;
            return new(index, fee, date);
        }
        return today >= Reviewed && expiry <= ValidThrough ? new(index, null, Reviewed) : null;
    }

    internal decimal RoundTrip(decimal sell, decimal buy, decimal buyBack, decimal hedgeSale) =>
        allIn ?? (Orders(sell, buy) + Orders(hedgeSale, buyBack));

    // At the protective strike only the short is ITM. Beyond it the exercised long
    // incurs its own brokerage and STT on intrinsic, not a second sale of both legs.
    internal decimal Settlement(decimal sell, decimal buy, decimal hedgeIntrinsic) =>
        allIn ?? (Orders(sell, buy) + (hedgeIntrinsic > 0 ? 40 : 20) * 1.18m + Rupees(hedgeIntrinsic * 0.0015m));

    private decimal Orders(decimal sold, decimal bought)
    {
        var turnover = sold + bought;
        var taxable = 2 * 20 + Paise(turnover * exchangeRate) + Paise(turnover * 0.000001m);
        return taxable + Paise(taxable * 0.18m) + Rupees(sold * 0.0015m) + Rupees(bought * 0.00003m);
    }

    private static decimal Paise(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    private static decimal Rupees(decimal amount) => decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
}
