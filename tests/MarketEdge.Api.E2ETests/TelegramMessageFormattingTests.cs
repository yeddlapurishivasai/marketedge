using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class TelegramMessageFormattingTests
{
    [Fact]
    public void BoldEntitiesUseUtf16OffsetsAndKeepLiteralPunctuation()
    {
        var result = TelegramMessageFormatting.Render("\U0001f600\n**Header & <value>**\n\n**BRK.B**\nQuantity cap: 10");
        Assert.Equal("\U0001f600\nHeader & <value>\n\nBRK.B\nQuantity cap: 10", result.Text);
        Assert.Equal(new[] { new TelegramTextEntity("bold", 3, 16), new("bold", 21, 5) }, result.Entities);
        foreach (var entity in result.Entities)
            Assert.False(char.IsLowSurrogate(result.Text[entity.Offset]));
        var body = JsonSerializer.SerializeToElement(TelegramTopicTestSender.TopicRequest(-1001234, 17, result),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(result.Text, body.GetProperty("text").GetString());
        Assert.Equal(2, body.GetProperty("entities").GetArrayLength());
        Assert.Equal("bold", body.GetProperty("entities")[0].GetProperty("type").GetString());
        Assert.Equal(3, body.GetProperty("entities")[0].GetProperty("offset").GetInt32());
        Assert.False(body.TryGetProperty("parse_mode", out _));
        Assert.True(body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
    }

    [Fact]
    public void LegacyPlainTextRemainsLiteralAndMalformedHeadingsAreRejected()
    {
        const string plain = "[US Swing] BRK.B: price < 100 & SL > 90; qty <= 10";
        var result = TelegramMessageFormatting.Render(plain);
        Assert.Equal(plain, result.Text);
        Assert.Empty(result.Entities);
        Assert.Throws<ArgumentException>(() => TelegramMessageFormatting.Render("**Unclosed"));
        Assert.Throws<ArgumentException>(() => TelegramMessageFormatting.Render("****"));
    }

    [Fact]
    public void MultipartBoundariesNeverBreakBoldMarkersOrUnicode()
    {
        var text = new string('A', 267) + "**Heading**\n\n" + new string('B', 268) + "**\U0001f600 Bold**\n" + new string('C', 400);
        var parts = TelegramPortfolioMessages.Split(text, 320, "**Watchlist**");
        Assert.True(parts.Count > 1);
        Assert.All(parts, part =>
        {
            Assert.InRange(part.Length, 1, 320);
            var rendered = TelegramMessageFormatting.Render(part);
            Assert.DoesNotContain("**", rendered.Text);
            Assert.All(rendered.Entities, entity =>
            {
                Assert.InRange(entity.Offset + entity.Length, 1, rendered.Text.Length);
                Assert.False(char.IsLowSurrogate(rendered.Text[entity.Offset]));
                Assert.False(char.IsHighSurrogate(rendered.Text[entity.Offset + entity.Length - 1]));
            });
        });
        Assert.Equal(text, string.Concat(parts.Select(p => p[(p.IndexOf('\n') + 1)..])));
        Assert.Throws<ArgumentException>(() => TelegramPortfolioMessages.Split("**" + new string('A', 500) + "**", 320, "Paper"));
        var closingAtBoundary = new string('A', 271) + "**Heading**";
        Assert.All(TelegramPortfolioMessages.Split(closingAtBoundary, 320, "Paper"),
            part => Assert.DoesNotContain("**", TelegramMessageFormatting.Render(part).Text));
    }

    [Fact]
    public void CurrentAndPreviewWatchlistsUseBoldSectionsAndOneStockPerLine()
    {
        foreach (var preview in new[] { false, true })
        {
            var message = TelegramMessageFormatting.Render(TelegramPortfolioMessages.Watchlist("us",
                new(2026, 11, 30), ["BRK.B", "AAPL"], preview));
            Assert.Equal($"[US Swing] {(preview ? "Unpublished watchlist preview" : "Current watchlist")}\n"
                + "Session: 2026-11-30\n\nStocks (2)\n1. BRK.B\n2. AAPL", message.Text);
            Assert.Equal(2, message.Entities.Count);
        }
        Assert.EndsWith("Stocks (0)\nNone.", TelegramMessageFormatting.Render(
            TelegramPortfolioMessages.Watchlist("india", new(2026, 11, 30), [], false)).Text);
    }
}
