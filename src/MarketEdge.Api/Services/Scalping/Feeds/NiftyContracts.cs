using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace MarketEdge.Api.Services.Scalping;

internal sealed class NiftyContracts(Dictionary<long, OptionContract> options, Dictionary<string, int>? freezeLimits = null)
{
    internal int MaxUnits(OptionContract contract, int cap) =>
        freezeLimits?.TryGetValue(contract.InstrumentId, out var limit) == true ? Math.Min(limit, cap) : cap;

    private readonly IGrouping<decimal, KeyValuePair<long, OptionContract>>[] strikes = options
        .GroupBy(pair => pair.Value.Expiry).OrderBy(group => group.Key).FirstOrDefault()?
        .GroupBy(pair => pair.Value.Strike).OrderBy(group => group.Key).ToArray() ?? [];

    internal OptionContract? Find(long id) => options.GetValueOrDefault(id);

    internal OptionContract HistoricalAtm(DateOnly expiry, decimal spot, string right)
    {
        // The live master is only an ID lookup. Never roll an expired weekly to a newer series.
        var strike = decimal.Round(spot / 50m, 0, MidpointRounding.AwayFromZero) * 50m;
        return options.Values.SingleOrDefault(c => c.Expiry == expiry && c.Strike == strike && c.Right == right)
            ?? throw new PortfolioError(409, FormattableString.Invariant(
                $"No verified contract for NIFTY {strike} {right} expiring {expiry:yyyy-MM-dd}."));
    }

    internal long? HeldId(OptionContract? held) =>
        held is not null && long.TryParse(held.InstrumentId, out var id) && Find(id) == held ? id : null;

    internal IEnumerable<long> Nearby(decimal spot, int radius)
    {
        if (strikes.Length == 0) yield break;
        var center = 0;
        while (center + 1 < strikes.Length && spot * 2 >= strikes[center].Key + strikes[center + 1].Key) ++center;
        for (var i = Math.Max(0, center - radius); i <= Math.Min(strikes.Length - 1, center + radius); ++i)
            foreach (var pair in strikes[i]) yield return pair.Key;
    }

    internal static NiftyContracts Read(Stream stream, string provider, long indexId, DateOnly today, CancellationToken ct)
    {
        using var csv = new TextFieldParser(stream);
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? throw new InvalidDataException();
        int Column(string name)
        {
            var n = Array.IndexOf(header, name);
            return n >= 0 && Array.LastIndexOf(header, name) == n ? n : throw new InvalidDataException();
        }
        var sahi = provider == "sahi";
        var freeze = sahi ? Array.IndexOf(header, "freeze_quantity") : -1;
        var limits = new Dictionary<string, int>();
        int id = Column(sahi ? "id" : "instrument_token"), symbol = Column(sahi ? "symbol" : "tradingsymbol"),
            name = Column(sahi ? "company_name" : "name"), underlying = sahi ? Column("underlying_symbol") : name,
            segment = Column("segment"), exchange = Column("exchange"), type = Column("instrument_type"),
            right = sahi ? Column("option_type") : type, expiry = Column(sahi ? "expiry_date" : "expiry"),
            strike = Column(sahi ? "strike_price" : "strike"), lot = Column("lot_size"), tick = Column("tick_size");
        var options = new Dictionary<long, OptionContract>();
        var unique = new HashSet<(DateOnly, decimal, string)>();
        var foundIndex = false;
        var culture = CultureInfo.InvariantCulture;
        while (!csv.EndOfData)
        {
            ct.ThrowIfCancellationRequested();
            var row = csv.ReadFields();
            if (row?.Length != header.Length) throw new InvalidDataException();
            if (row[exchange] == "NSE" && (sahi
                ? row[segment] == "NSE" && row[type] == "IDX" && row[name].Equals("Nifty 50", StringComparison.OrdinalIgnoreCase)
                : row[segment] == "INDICES" && row[symbol] == "NIFTY 50"))
            {
                if (foundIndex || row[id] != indexId.ToString(culture)) throw new InvalidDataException();
                foundIndex = true;
                continue;
            }
            if (row[underlying] != "NIFTY" || (sahi
                ? row[exchange] != "NSE" || row[segment] != "NFO" || row[type] != "OPTIDX"
                : row[exchange] != "NFO" || row[segment] != "NFO-OPT")) continue;
            var date = DateOnly.ParseExact(row[expiry], sahi ? "dd-MM-yyyy" : "yyyy-MM-dd", culture);
            if (date < today) continue;
            var token = long.Parse(row[id], NumberStyles.None, culture);
            var contract = new OptionContract(provider, row[symbol], token.ToString(culture), date,
                decimal.Parse(row[strike], NumberStyles.AllowDecimalPoint, culture), row[right],
                int.Parse(row[lot], NumberStyles.None, culture), decimal.Parse(row[tick], NumberStyles.AllowDecimalPoint, culture));
            if (freeze >= 0 && row[freeze].Length > 0)
            {
                var maximum = int.Parse(row[freeze], NumberStyles.None, culture);
                if (maximum > 0) limits[contract.InstrumentId] = maximum;
            }
            if (token <= 0 || token == indexId || contract.Strike <= 0 || contract.TickSize <= 0 || contract.LotSize <= 0 ||
                contract.Right is not ("CE" or "PE") || !contract.Symbol.StartsWith("NIFTY", StringComparison.Ordinal) ||
                !unique.Add((date, contract.Strike, contract.Right)) || !options.TryAdd(token, contract))
                throw new InvalidDataException();
        }
        if (!foundIndex) throw new PortfolioError(409, "NIFTY 50 could not be verified in the instrument master.");
        return new(options, limits);
    }
}

internal readonly record struct FeedPacket(long Id, decimal Price, DateTimeOffset? ExchangeAt,
    string? Right = null, decimal Bid = 0, int BidUnits = 0, decimal Ask = 0, int AskUnits = 0);

internal sealed class QuoteBook(INiftyProvider provider, NiftyContracts contracts)
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);
    private readonly HashSet<long> subscribed = [];
    private readonly HashSet<long> seen = [];
    private readonly Dictionary<long, OptionDepth> depth = [];

    internal long[] Subscribe(decimal? price, OptionContract? held)
    {
        IEnumerable<long> ids = price.HasValue ? contracts.Nearby(price.Value, 2) : [provider.IndexId];
        if (contracts.HeldId(held) is { } id) ids = ids.Append(id);
        var added = ids.Where(subscribed.Add).ToArray();
        if (subscribed.Count > 1000) throw new PortfolioError(429, "Market data subscription limit reached.");
        return added;
    }

    internal static bool Fresh(DateTimeOffset timestamp, DateTimeOffset now) => timestamp <= now && now - timestamp <= MaxAge;

    internal SpotTick? Apply(FeedPacket packet, DateTimeOffset received, OptionContract? held)
    {
        var id = packet.Id;
        if (!subscribed.Contains(id)) return null;
        // A Sahi index has no exchange timestamp. Never advance on the initial cached snapshot.
        if (provider.DiscardInitialSnapshot && seen.Add(id)) return null;
        if (id == provider.IndexId)
        {
            if (packet.Right is not null || packet.Price <= 0 ||
                packet.ExchangeAt is { } stamp && !Fresh(stamp, received))
                throw new PortfolioError(409, "Invalid or stale NIFTY spot update.");
            var ids = contracts.Nearby(packet.Price, 0);
            if (contracts.HeldId(held) is { } heldId) ids = ids.Append(heldId);
            var quotes = ids.Distinct().Select(id => depth.GetValueOrDefault(id)).OfType<OptionDepth>()
                .Where(q => Fresh(q.ReceivedAt, received) && q.ExchangeAt is { } at && Fresh(at, received)).ToArray();
            return new(packet.Price, received, packet.ExchangeAt, quotes);
        }

        depth.Remove(id, out var old);
        if (contracts.Find(id) is not { } c || packet.Right is null || packet.Right != "" && packet.Right != c.Right ||
            packet.ExchangeAt is not { } time || !Fresh(time, received) || time < old?.ExchangeAt ||
            packet.Bid <= 0 || packet.Ask < packet.Bid || packet.BidUnits <= 0 || packet.AskUnits <= 0 ||
            packet.Bid % c.TickSize != 0 || packet.Ask % c.TickSize != 0) return null;
        depth[id] = new(c, packet.Bid, packet.BidUnits, packet.Ask, packet.AskUnits, received, time);
        return null;
    }
}
