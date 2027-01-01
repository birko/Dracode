using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Server.Services;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// What is running and what it costs (TASK-046), over the services Warden's <c>agent_status</c> and Keeper's
/// <c>view_cost_report</c> read. Both show the caller's own projects; an admin (<c>view_all</c>) sees every project's
/// agents with <c>?scope=all</c>, and every record of the cost report, by project too, with the budgets.
/// </summary>
public static class AgentsAndCostEndpoints
{
    public static RouteGroupBuilder MapAgentsAndCostEndpoints(this RouteGroupBuilder api)
    {
        // GET /api/v1/agents/active[?scope=all] — the projects with a Drake or an active Kobold, each with what runs
        api.MapGet("/agents/active", (string? scope, ICurrentUser user, IProjectRepository projects, AgentStatusService agents) =>
                Results.Ok(agents.Running(ProjectVisibility.VisibleProjects(user, projects, scope))))
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // GET /api/v1/cost-report?period=daily|monthly — usage today or this calendar month (UTC)
        api.MapGet("/cost-report", async (string? period, ICurrentUser user, IProjectRepository projects,
                IServiceProvider services, BudgetSettingsService budgets, CancellationToken ct) =>
            {
                var now = DateTime.UtcNow;
                DateTime from;
                DateTime to;
                switch (period ?? "daily")
                {
                    case "daily":
                        from = now.Date;
                        to = from.AddDays(1);
                        break;
                    case "monthly":
                        from = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                        to = from.AddMonths(1);
                        break;
                    default:
                        return Results.BadRequest(new { error = "period must be 'daily' or 'monthly'" });
                }

                var admin = user.SeesEverything(KoboldLairPermissionChecker.ViewAll);
                var usage = services.GetService<Birko.AI.Resilience.Stores.IUsageRepository>() is { } repo
                    ? await repo.GetUsageByProviderAndProjectAsync(from, to, ct)
                    : new List<Birko.AI.Resilience.Stores.ProviderProjectUsageSummary>();
                if (!admin)
                {
                    var own = ProjectVisibility.VisibleProjects(user, projects, null).Select(p => p.Id).ToHashSet();
                    usage = usage.Where(u => u.ProjectId != null && own.Contains(u.ProjectId)).ToList();
                }

                var byProvider = usage.GroupBy(u => u.Provider)
                    .Select(g => new { provider = g.Key, requests = g.Sum(u => u.TotalRequests), tokens = g.Sum(u => (long)u.TotalTokens), costUsd = Math.Round(g.Sum(u => u.TotalCostUsd), 6) })
                    .OrderByDescending(p => p.costUsd).ThenBy(p => p.provider, StringComparer.Ordinal).ToList();
                var totals = new
                {
                    requests = usage.Sum(u => u.TotalRequests),
                    tokens = usage.Sum(u => (long)u.TotalTokens),
                    costUsd = Math.Round(usage.Sum(u => u.TotalCostUsd), 6)
                };
                var periodName = period ?? "daily";
                if (!admin)
                    return Results.Ok(new { period = periodName, from, to, totals, byProvider });

                var byProject = usage.GroupBy(u => u.ProjectId)
                    .Select(g => new
                    {
                        projectId = g.Key,
                        projectName = g.Key is null ? null : projects.GetById(g.Key)?.Name,
                        requests = g.Sum(u => u.TotalRequests),
                        tokens = g.Sum(u => (long)u.TotalTokens),
                        costUsd = Math.Round(g.Sum(u => u.TotalCostUsd), 6)
                    })
                    .OrderByDescending(p => p.costUsd).ToList();
                return Results.Ok(new { period = periodName, from, to, totals, byProvider, byProject, budget = await budgets.GetAsync(ct) });
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        return api;
    }
}
