using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal sealed record AzureSwingBinding(Guid ChatPlanner, Guid Planner, Guid Executor)
{
    public static AzureSwingBinding? For(IConfiguration? config, PaperPortfolio row)
    {
        var binding = config?.GetSection("Portfolios:AzureSwing");
        if (binding is null || row.Archived || row.Strategy != "long_swing" || row.Market is not ("india" or "us")
            || !Matches("TenantId", row.TenantId) || !Matches("OwnerId", row.OwnerId) || !Matches(row.Market, row.Id))
            return null;

        if (!Id("ChatPlanner", out var chat) || !Id("Planner", out var planner) || !Id("Executor", out var executor)
            || chat == planner || chat == executor || planner == executor)
            throw new PortfolioError(503, "The Azure Swing workload binding is invalid.");
        return new(chat, planner, executor);

        bool Id(string key, out Guid id) => Guid.TryParse(binding[key], out id) && id != Guid.Empty;
        bool Matches(string key, Guid expected) => Id(key, out var value) && value == expected;
    }

    public bool Allows(PortfolioActor actor, string capability, bool interactiveWatchlist) => capability switch
    {
        "plan" => actor.PrincipalId == Planner ||
            (actor.PrincipalId == ChatPlanner &&
                (interactiveWatchlist ? actor.ScheduleJobId is null : actor.ScheduleJobId.HasValue)),
        "execute" => actor.PrincipalId == Executor,
        "embeddedSchedule" => actor.ScheduleJobId is null && actor.PrincipalId == ChatPlanner,
        "manualPaperRun" => actor.PrincipalId == ChatPlanner,
        _ => false
    };
}
