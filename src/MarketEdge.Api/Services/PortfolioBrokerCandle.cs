using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public interface IKiteSwingCandleClient
{
    Task<decimal?> ReadCloseAsync(string apiKey, string accessToken, string symbol, DateTimeOffset candleEnd,
        CancellationToken ct);
}

public sealed class BrokerCandles(BrokerSessions sessions, IKiteSwingCandleClient kite, SahiCandleClient sahi,
    CandleReads? reads = null)
{
    internal async Task<PortfolioObservedPrice?> ReadAsync(PortfolioActor owner, string ticker, DateTimeOffset end,
        CancellationToken ct, Guid? accountId = null)
    {
        var (account, key, token) = await sessions.DataAsync(owner, ct, accountId);
        try
        {
            Task<decimal?> Fetch(CancellationToken cancellation) => account.Broker switch
            {
                "zerodha" => kite.ReadCloseAsync(key, token, ticker, end, cancellation),
                "sahi" => sahi.ReadCloseAsync(token, ticker, end, cancellation),
                _ => throw new PortfolioError(503, "broker-not-configured")
            };
            var price = reads == null ? await Fetch(ct) :
                await reads.ReadAsync(account.Broker, account.Id, account.Version, "india", ticker, end, Fetch, ct);
            await sessions.CheckAsync(account, ct, accountId);
            return price.HasValue ? new(ticker, price.Value, end.ToUniversalTime(), account.Broker) : null;
        }
        catch (KiteCandleException e) when (e.Code == KiteCandleException.ReloginRequired)
        { throw await sessions.RejectAsync(account, ct, accountId); }
        catch (KiteCandleException e) when (e.Code == KiteCandleException.QuotePermissionDenied)
        { throw new PortfolioError(403, "quote-permission-denied"); }
        catch (KiteCandleException) { throw new PortfolioError(503, "provider-unavailable"); }
    }
}

public sealed partial class PortfolioService
{
    internal async Task<PortfolioObservedPrice?> ReadBrokerCandleAsync(PortfolioActor agent, Guid id, string ticker,
        DateTimeOffset windowEnd, BrokerCandles candles, CancellationToken ct, bool ownerCommand = false)
    {
        var portfolio = await db.Set<PaperPortfolio>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id && p.TenantId == agent.TenantId, ct) ?? throw Missing();
        await AuthorizeAsync(portfolio, agent, ownerCommand ? "manualPaperRun" : "execute", ct);
        if (portfolio.Archived || portfolio.Market != "india" || portfolio.Strategy != "long_swing") throw Missing();
        if (!ValidTicker(ticker) || !char.IsAsciiLetterOrDigit(ticker[0])) throw Invalid("Invalid NSE symbol.");

        var now = clock.GetUtcNow();
        var session = await PaperEvaluationSessionAsync(portfolio, now, ct);
        if (session is null || windowEnd <= session.Open || windowEnd != PaperEvaluationWindow(session, now))
            throw Conflict("not-current-candle");

        var held = await SwingPositions(portfolio).AsNoTracking()
            .AnyAsync(p => p.Status == "open" && p.Ticker == ticker, ct);
        if (!held && !await (from item in ActiveItems(portfolio, session.Date, now)
                             join plan in SessionPlans(portfolio, session, now) on item.PortfolioId equals plan.PortfolioId
                             where item.Ticker == ticker
                             select item.Id).AnyAsync(ct))
            throw Missing();

        // The broker connection belongs to the portfolio owner, not to the app making the tool call.
        var quote = await candles.ReadAsync(new(portfolio.TenantId, portfolio.OwnerId), ticker, windowEnd, ct, agent.Worker?.AccountId);
        var finished = clock.GetUtcNow();
        var deadline = windowEnd == session.Close ? session.Close.AddMinutes(5) : session.Close;
        if (finished < now || finished >= deadline || windowEnd != PaperEvaluationWindow(session, finished))
            throw Conflict("not-current-candle");
        return quote;
    }
}
