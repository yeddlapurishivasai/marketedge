using System.Text.Json;
using MarketEdge.Api.Models;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.E2ETests;

public sealed class TelegramWatchlistRunSummaryTests
{
    [Fact]
    public void SummaryPreservesRankedSymbolsAndReportsPerRunCounts()
    {
        var summary = new TelegramWatchlistRunSummary(237, ["TCS", "RELIANCE", "INFY"], ["RELIANCE"]);
        Assert.Equal("""
            **Run summary**
            Looked at: 237
            Shortlisted: 3
            Selected: 1

            **AI-shortlisted finalists**
            1. TCS
            2. RELIANCE
            3. INFY

            **Selected for watchlist this run**
            1. RELIANCE
            """.ReplaceLineEndings("\n"), TelegramSettingsService.FormatWatchlistRunSummary(summary));
    }

    [Fact]
    public void EmptySelectionKeepsActualShortlistAndKnownNoScreeningHasZeroCounts()
    {
        var none = TelegramSettingsService.FormatWatchlistRunSummary(new(12, ["TCS", "INFY"], []));
        Assert.Contains("Looked at: 12\nShortlisted: 2\nSelected: 0", none);
        Assert.Contains("**AI-shortlisted finalists**\n1. TCS\n2. INFY", none);
        Assert.EndsWith("**Selected for watchlist this run**\nNone.", none);
        var replay = TelegramSettingsService.FormatWatchlistRunSummary(new(0, [], []));
        Assert.Contains("Looked at: 0\nShortlisted: 0\nSelected: 0", replay);
        var missing = TelegramSettingsService.FormatWatchlistRunSummary(null);
        Assert.Contains("Counts unavailable", missing);
        Assert.DoesNotContain("Looked at: 0", missing);
    }

    [Fact]
    public void InvalidCountsSymbolsSubsetsAndMissingFieldsAreExplicitlyRejected()
    {
        TelegramWatchlistRunSummary[] invalid =
        [
            new(null, [], []),
            new(-1, [], []),
            new(0, ["TCS"], []),
            new(1, ["TCS"], ["INFY"]),
            new(2, ["TCS", "TCS"], []),
            new(1, ["TCS"], ["TCS", "TCS"]),
            new(1, ["<script>"], []),
            new(1, ["tcs"], []),
            new(11, Enumerable.Range(0, 11).Select(i => $"T{i}").ToArray(), []),
        ];
        foreach (var summary in invalid)
            Assert.Equal(400, Assert.Throws<PortfolioError>(() =>
                TelegramSettingsService.FormatWatchlistRunSummary(summary)).Status);
        var incomplete = JsonSerializer.Deserialize<TelegramWatchlistRunSummary>(
            """{"shortlistedTickers":[],"selectedTickers":[]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(400, Assert.Throws<PortfolioError>(() =>
            TelegramSettingsService.FormatWatchlistRunSummary(incomplete)).Status);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TelegramWatchlistRunSummary>(
            """{"screenedCount":1,"shortlistedTickers":[],"selectedTickers":[],"message":"invented"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void MaximumRequestFitsRouteLimitAndFullMessageFitsTelegramLimit()
    {
        var current = Enumerable.Range(0, 100).Select(i => $"A{i:D2}" + new string('A', 27)).ToArray();
        var summary = new TelegramWatchlistRunSummary(int.MaxValue, current[..10], current[..10]);
        var request = new TelegramWatchlistRequest(Guid.NewGuid(), PlanId: Guid.NewGuid(),
            RunStatus: "already_published", RunSummary: summary);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.InRange(bytes.Length, 513, 2048);
        var message = TelegramPortfolioMessages.Watchlist("india", new(2026, 11, 30), current, false)
            + "\n\n" + TelegramSettingsService.FormatWatchlistRunSummary(summary)
            + "\n\n**Watchlist run complete**\nExisting plan retained.";
        Assert.Contains(current[9], message);
        var plans = current.Select(t => new TelegramWatchlistPlan(t, 100, 102, 95, 10,
            new(2026, 12, 1), new(2026, 12, 14), "active")).ToArray();
        var complete = message + "\n\n" + TelegramPortfolioMessages.WatchlistPlans(plans, "INR");
        var parts = TelegramPortfolioMessages.Split(complete, 4096, "[India Swing] Watchlist");
        Assert.True(parts.Count > 1);
        Assert.All(parts, part => Assert.InRange(part.Length, 1, 4096));
        Assert.All(parts, part => Assert.InRange(TelegramMessageFormatting.Render(part).Text.Length, 1, 4096));
        Assert.Equal(complete, string.Concat(parts.Select(part => part[(part.IndexOf('\n') + 1)..])));
    }
}
