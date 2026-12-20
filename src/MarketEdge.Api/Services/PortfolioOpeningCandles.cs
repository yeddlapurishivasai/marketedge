using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Api.Services;

public sealed partial class PortfolioService
{
    internal static TimeZoneInfo ExchangeZone(string market) => TimeZoneInfo.FindSystemTimeZoneById(market switch
    {
        "india" => "Asia/Kolkata",
        "us" => "America/New_York",
        _ => throw Invalid("Choose India or US.")
    });

    public static DateOnly ExchangeDay(string market, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, ExchangeZone(market)).DateTime);

    internal static PortfolioExchangeSession RegularHours(string market, DateOnly date)
    {
        var india = market == "india";
        var zone = ExchangeZone(market);
        DateTimeOffset At(int hour, int minute) =>
            TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new(hour, minute)), zone);
        return new(market, date, At(9, india ? 15 : 30), india ? At(15, 30) : At(16, 0),
            india ? "^NSEI" : "^GSPC", default);
    }

    // This key groups all reviews of the same close. Only a real candle can open a market.
    private static PortfolioExchangeSession NextReviewWindow(PortfolioExchangeSession completed) =>
        RegularHours(completed.Market, completed.Date.AddDays(1));

    public async Task<bool> ObserveOpeningAsync(string market, DateOnly day, IManualYahooCandle prices, CancellationToken ct)
    {
        var hours = RegularHours(market, day);
        var end = hours.Open.AddMinutes(5);
        if (clock.GetUtcNow() < end) return false;
        if (await db.Set<PortfolioExchangeSession>().AnyAsync(s => s.Market == market && s.Date == day, ct)) return true;
        var price = await prices.ReadAsync(market, hours.Source, end, ct);
        if (price is not > 0) return false;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [portfolio].[OpeningCandles] ([Market],[Date],[Open],[Close],[Source],[VerifiedAt],[CandleClose])
            SELECT {market},{day},{hours.Open},{hours.Close},{hours.Source},{clock.GetUtcNow()},{price.Value}
            WHERE NOT EXISTS (SELECT 1 FROM [portfolio].[OpeningCandles] WITH (UPDLOCK,HOLDLOCK)
                WHERE [Market]={market} AND [Date]={day})
            """, ct);
        return true;
    }
}
