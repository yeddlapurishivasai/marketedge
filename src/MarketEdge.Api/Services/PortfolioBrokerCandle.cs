using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public interface IKiteSwingCandleClient
{
    Task<decimal?> ReadCloseAsync(string apiKey, string accessToken, string symbol, DateTimeOffset candleEnd,
        CancellationToken ct);
}

public sealed class BrokerCandles(BrokerSessions sessions, IKiteSwingCandleClient kite, SahiCandleClient sahi)
{
    internal async Task<PortfolioObservedPrice?> ReadAsync(PortfolioActor owner, string ticker, DateTimeOffset end, CancellationToken ct)
    {
        var (account, key, token) = await sessions.DataAsync(owner, ct);
        try
        {
            var price = account.Broker switch
            {
                "zerodha" => await kite.ReadCloseAsync(key, token, ticker, end, ct),
                "sahi" => await sahi.ReadCloseAsync(token, ticker, end, ct),
                _ => throw new PortfolioError(503, "broker-not-configured")
            };
            await sessions.CheckAsync(account, ct);
            return price.HasValue ? new(ticker, price.Value, end.ToUniversalTime(), account.Broker) : null;
        }
        catch (KiteCandleException e) when (e.Code == KiteCandleException.ReloginRequired)
        { throw await sessions.RejectAsync(account, ct); }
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
        if (!held && !await (from item in db.Set<PortfolioWatchItem>()
                             join plan in db.Set<PortfolioPlan>() on item.PortfolioId equals plan.PortfolioId
                             where item.PortfolioId == id && plan.PortfolioId == id && plan.Active
                                 && plan.TargetSession == session.Date && plan.ProfileVersion == portfolio.ProfileVersion
                                 && item.FirstSession <= session.Date
                                 && item.LastSession >= session.Date && item.Status == "active" && item.Ticker == ticker
                             select item.Id).AnyAsync(ct))
            throw Missing();

        // The broker connection belongs to the portfolio owner, not to the app making the tool call.
        var quote = await candles.ReadAsync(new(portfolio.TenantId, portfolio.OwnerId), ticker, windowEnd, ct);
        var finished = clock.GetUtcNow();
        var deadline = windowEnd == session.Close ? session.Close.AddMinutes(5) : session.Close;
        if (finished < now || finished >= deadline || windowEnd != PaperEvaluationWindow(session, finished))
            throw Conflict("not-current-candle");
        return quote;
    }
}
