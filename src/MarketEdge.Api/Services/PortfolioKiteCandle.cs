using System.Security.Cryptography;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public interface IKiteSwingCandleClient
{
    Task<decimal?> ReadCloseAsync(string apiKey, string accessToken, string symbol, DateTimeOffset candleEnd,
        CancellationToken ct);
}

public sealed partial class PortfolioService
{
    public async Task<PortfolioObservedPrice?> ReadKiteCandleAsync(PortfolioActor agent, Guid id, string ticker,
        DateTimeOffset windowEnd, OptionsSettings settings, OptionsTokenCipher cipher, IKiteSwingCandleClient kite,
        CancellationToken ct) =>
        await ReadKiteCandleCoreAsync(agent, id, ticker, windowEnd, settings, cipher, kite, ct, ownerCommand: false);

    private async Task<PortfolioObservedPrice?> ReadKiteCandleCoreAsync(PortfolioActor agent, Guid id, string ticker,
        DateTimeOffset windowEnd, OptionsSettings settings, OptionsTokenCipher cipher, IKiteSwingCandleClient kite,
        CancellationToken ct, bool ownerCommand)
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
        var ownerKey = $"{portfolio.TenantId:D}:{portfolio.OwnerId:D}";
        var connection = await db.OptionsConnections.AsNoTracking().SingleOrDefaultAsync(b => b.UserKey == ownerKey, ct);
        if (connection?.Status != "connected" || string.IsNullOrEmpty(connection.EncryptedToken)
            || connection.ExpiresAt is null || connection.ExpiresAt <= now.UtcDateTime)
            throw Conflict("relogin-required");
        if (!settings.Configured) throw new PortfolioError(503, "broker-not-configured");

        string token;
        try { token = cipher.Decrypt(connection.UserKey, connection.EncryptedToken); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new PortfolioError(503, "broker-credential-unavailable");
        }

        decimal? price;
        try { price = await kite.ReadCloseAsync(settings.KiteApiKey, token, ticker, windowEnd, ct); }
        catch (KiteCandleException ex) when (ex.Code == KiteCandleException.ReloginRequired)
        {
            // A late rejection of yesterday's token must not disconnect a new morning login.
            var changed = await db.OptionsConnections
                .Where(b => b.Id == connection.Id && b.Status == "connected" && b.UpdatedAt == connection.UpdatedAt
                    && b.EncryptedToken == connection.EncryptedToken)
                .ExecuteUpdateAsync(set => set.SetProperty(b => b.Status, "relogin-required")
                    .SetProperty(b => b.EncryptedToken, (string?)null)
                    .SetProperty(b => b.LastError, "Zerodha rejected the saved session. Log in again.")
                    .SetProperty(b => b.UpdatedAt, clock.GetUtcNow().UtcDateTime), ct);
            throw Conflict(changed == 1 ? "relogin-required" : "broker-session-changed");
        }
        catch (KiteCandleException ex) when (ex.Code == KiteCandleException.QuotePermissionDenied)
        {
            throw new PortfolioError(403, "quote-permission-denied");
        }
        catch (KiteCandleException) { throw new PortfolioError(503, "provider-unavailable"); }

        var finished = clock.GetUtcNow();
        var deadline = windowEnd == session.Close ? session.Close.AddMinutes(5) : session.Close;
        if (finished < now || finished >= deadline || windowEnd != PaperEvaluationWindow(session, finished))
            throw Conflict("not-current-candle");
        if (connection.ExpiresAt <= finished.UtcDateTime) throw Conflict("relogin-required");
        return price.HasValue ? new(ticker, price.Value, windowEnd.ToUniversalTime(), "zerodha") : null;
    }
}
