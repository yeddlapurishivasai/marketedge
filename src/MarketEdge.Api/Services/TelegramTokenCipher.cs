using System.Security.Cryptography;
using System.Text;
using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

public sealed class TelegramTokenCipher(IConfiguration config)
{
    private AesGcm Cipher()
    {
        var key = new byte[32];
        if (!Convert.TryFromBase64String(config["Portfolios:Telegram:TokenKey"] ?? "", key, out var length) || length != key.Length)
            throw new PortfolioError(503, "Telegram credential encryption is not configured.");
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Scope(TelegramOwnerBot b) => Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"marketedge/telegram/v1/{b.TenantId:D}/{b.OwnerId:D}/{b.IntegrationId:D}/{b.BotUserId}"));

    internal byte[] Protect(TelegramOwnerBot bot, string value)
    {
        using var cipher = Cipher();
        var plain = Encoding.ASCII.GetBytes(value);
        var encoded = new byte[28 + plain.Length];
        try
        {
            RandomNumberGenerator.Fill(encoded.AsSpan(0, 12));
            cipher.Encrypt(encoded.AsSpan(0, 12), plain, encoded.AsSpan(28), encoded.AsSpan(12, 16), Scope(bot));
            return encoded;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal string Unprotect(TelegramOwnerBot bot)
    {
        using var cipher = Cipher();
        var encoded = bot.Ciphertext;
        if (encoded.Length < 29) throw new PortfolioError(503, "Telegram credential is unavailable.");
        var plain = new byte[encoded.Length - 28];
        try
        {
            cipher.Decrypt(encoded.AsSpan(0, 12), encoded.AsSpan(28), encoded.AsSpan(12, 16), plain, Scope(bot));
            return Encoding.ASCII.GetString(plain);
        }
        catch (CryptographicException) { throw new PortfolioError(503, "Telegram credential is unavailable."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
