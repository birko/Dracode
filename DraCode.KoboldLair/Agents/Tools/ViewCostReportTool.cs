using System.Text;
using Birko.AI.Resilience.Services;
using Birko.AI.Resilience.Stores;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Dragon tool for viewing LLM cost and usage reports.
    /// </summary>
    public class ViewCostReportTool : Tool
    {
        private readonly CostTrackingService _costTracker;
        private readonly ProviderRateLimiter? _rateLimiter;
        private readonly CallerProjects _projects;
        private readonly KoboldLairConfiguration _config;
        private readonly IUsageRepository? _usage;

        private const string ServerWideOnly = "That figure is the whole server's, and only an administrator may see it. " +
            "Use 'summary', 'daily' or 'project' for the user's own projects.";

        /// <param name="config">The live configuration: a budget set in Settings is written over its budgets (TASK-163).</param>
        /// <param name="usage">The usage records each budget's spend is read from; null when none are kept.</param>
        public ViewCostReportTool(CostTrackingService costTracker, CallerProjects projects, KoboldLairConfiguration config,
            IUsageRepository? usage = null, ProviderRateLimiter? rateLimiter = null)
        {
            _config = config;
            _usage = usage;
            _costTracker = costTracker;
            _projects = projects;
            _rateLimiter = rateLimiter;
        }

        public override string Name => "view_cost_report";

        public override string Description =>
            "View LLM usage costs and rate limit status. Actions: 'summary' (today's usage by provider), " +
            "'daily' (last 7 days), 'project' (usage for a specific project), 'budget' (budget status), " +
            "'rate_limits' (current rate limit counters).";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action to perform",
                    @enum = new[] { "summary", "daily", "project", "budget", "rate_limits" }
                },
                project = new
                {
                    type = "string",
                    description = "Project ID or name (for 'project' action)"
                }
            },
            required = new[] { "action" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            var action = input.TryGetValue("action", out var a) ? a?.ToString() ?? "summary" : "summary";

            return action.ToLowerInvariant() switch
            {
                "summary" => await ExecuteSummaryAsync(cancellationToken),
                "daily" => await ExecuteDailyAsync(cancellationToken),
                "project" => await ExecuteProjectAsync(input, cancellationToken),
                "budget" or "rate_limits" when !_projects.SeesEverything => ServerWideOnly,
                "budget" => await ExecuteBudgetAsync(cancellationToken),
                "rate_limits" => ExecuteRateLimits(),
                _ => $"Unknown action: {action}. Use: summary, daily, project, budget, rate_limits"
            };
        }

        private async Task<string> ExecuteSummaryAsync(CancellationToken cancellationToken)
        {
            var today = DateTime.UtcNow.Date;
            if (!_projects.SeesEverything)
                return await OwnSummaryAsync(today, cancellationToken);

            var summary = await _costTracker.GetUsageSummaryAsync(today, today.AddDays(1), cancellationToken);

            if (summary.Count == 0)
                return "No usage recorded today.";

            var sb = new StringBuilder();
            sb.AppendLine("# Today's Usage Summary\n");
            sb.AppendLine("| Provider | Requests | Total Tokens | Est. Cost |");
            sb.AppendLine("|----------|----------|--------------|-----------|");

            var totalCost = 0.0;
            var totalTokens = 0L;
            foreach (var s in summary)
            {
                sb.AppendLine($"| {s.Provider} | {s.TotalRequests} | {s.TotalTokens:N0} | ${s.TotalCostUsd:F4} |");
                totalCost += s.TotalCostUsd;
                totalTokens += s.TotalTokens;
            }

            sb.AppendLine($"| **Total** | **{summary.Sum(s => s.TotalRequests)}** | **{totalTokens:N0}** | **${totalCost:F4}** |");
            return sb.ToString();
        }

        /// <summary>Today's usage of the caller's own projects; the providers' totals are the whole server's (TASK-360).</summary>
        private async Task<string> OwnSummaryAsync(DateTime today, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder("# Today's Usage of Your Projects\n\n| Project | Requests | Total Tokens | Est. Cost |\n|---------|----------|--------------|-----------|\n");
            var any = false;
            foreach (var project in _projects.All)
            {
                var usage = await _costTracker.GetProjectUsageAsync(project.Id, today, today.AddDays(1), cancellationToken);
                if (usage == null || usage.TotalRequests == 0)
                    continue;
                any = true;
                sb.AppendLine($"| {project.Name} | {usage.TotalRequests} | {usage.TotalTokens:N0} | ${usage.TotalCostUsd:F4} |");
            }
            return any ? sb.ToString() : "No usage recorded today for your projects.";
        }

        /// <summary>Requests, tokens and cost between two moments: the server's, or the caller's own projects'.</summary>
        private async Task<(int Requests, long Tokens, double Cost)> TotalsAsync(DateTime from, DateTime to, CancellationToken cancellationToken)
        {
            if (_projects.SeesEverything)
            {
                var all = await _costTracker.GetUsageSummaryAsync(from, to, cancellationToken);
                return (all.Sum(s => s.TotalRequests), all.Sum(s => (long)s.TotalTokens), all.Sum(s => s.TotalCostUsd));
            }
            var total = (Requests: 0, Tokens: 0L, Cost: 0.0);
            foreach (var project in _projects.All)
                if (await _costTracker.GetProjectUsageAsync(project.Id, from, to, cancellationToken) is { } usage)
                    total = (total.Requests + usage.TotalRequests, total.Tokens + usage.TotalTokens, total.Cost + usage.TotalCostUsd);
            return total;
        }

        private async Task<string> ExecuteDailyAsync(CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Last 7 Days Usage\n");
            sb.AppendLine("| Date | Requests | Tokens | Est. Cost |");
            sb.AppendLine("|------|----------|--------|-----------|");

            var totalCost = 0.0;
            for (int i = 0; i < 7; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var date = DateTime.UtcNow.Date.AddDays(-i);
                var (dayRequests, dayTokens, dayCost) = await TotalsAsync(date, date.AddDays(1), cancellationToken);
                totalCost += dayCost;

                if (dayRequests > 0)
                    sb.AppendLine($"| {date:yyyy-MM-dd} | {dayRequests} | {dayTokens:N0} | ${dayCost:F4} |");
                else
                    sb.AppendLine($"| {date:yyyy-MM-dd} | 0 | 0 | $0.0000 |");
            }

            sb.AppendLine($"\n**7-day total**: ${totalCost:F4}");
            return sb.ToString();
        }

        private async Task<string> ExecuteProjectAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("project", out var proj) || string.IsNullOrEmpty(proj?.ToString()))
                return "Error: 'project' is required for the 'project' action.";

            // An administrator may also name the id of a project that is gone, whose usage is kept
            var asked = proj.ToString()!;
            var project = _projects.Find(asked);
            if (project == null && !_projects.SeesEverything)
                return $"Project '{asked}' not found.";
            var projectId = project?.Id ?? asked;
            var usage = await _costTracker.GetProjectUsageAsync(projectId, DateTime.MinValue, DateTime.UtcNow, cancellationToken);
            if (usage == null || usage.TotalRequests == 0)
                return $"No usage recorded for project '{project?.Name ?? asked}'.";

            var sb = new StringBuilder();
            sb.AppendLine($"# Project Usage: {project?.Name ?? asked}\n");
            sb.AppendLine($"- **Total Requests**: {usage.TotalRequests}");
            sb.AppendLine($"- **Total Tokens**: {usage.TotalTokens:N0}");
            sb.AppendLine($"- **Estimated Cost**: ${usage.TotalCostUsd:F4}");

            return sb.ToString();
        }

        /// <summary>
        /// Each budget set, with its spend in the window enforcement uses (UTC), as the Budgets tab shows them (TASK-399).
        /// <see cref="CostTrackingService.CheckBudgetAsync"/> names a budget only once it is near its limit, so it cannot
        /// say which are set.
        /// </summary>
        private async Task<string> ExecuteBudgetAsync(CancellationToken cancellationToken)
        {
            var budget = _config.CostTracking.Budget;
            var sb = new StringBuilder();
            sb.AppendLine("# Budget Status\n");

            if (budget.DailyBudgetUsd <= 0 && budget.MonthlyBudgetUsd <= 0 && budget.ProjectBudgetUsd <= 0 && budget.TaskBudgetUsd <= 0)
            {
                sb.AppendLine("No budget limits configured.");
                sb.AppendLine("\nAn administrator sets them in Settings → Budgets, or in `appsettings.json` under `KoboldLair.CostTracking.Budget`:");
                sb.AppendLine("- `DailyBudgetUsd`: Daily spending limit");
                sb.AppendLine("- `MonthlyBudgetUsd`: Monthly spending limit");
                sb.AppendLine("- `ProjectBudgetUsd`: Per-project spending limit");
                return sb.ToString();
            }

            if (!_config.CostTracking.Enabled)
                sb.AppendLine("**Cost tracking is off**: no usage is recorded and no budget is enforced.\n");

            sb.AppendLine("| Budget | Status | Spent | Limit | Remaining |");
            sb.AppendLine("|--------|--------|-------|-------|-----------|");

            var today = DateTime.UtcNow.Date;
            if (budget.DailyBudgetUsd > 0)
                Row("Today", await SpentAsync(today, today.AddDays(1)), budget.DailyBudgetUsd);
            if (budget.MonthlyBudgetUsd > 0)
            {
                var month = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                Row("This month", await SpentAsync(month, month.AddMonths(1)), budget.MonthlyBudgetUsd);
            }
            if (budget.ProjectBudgetUsd > 0)
            {
                // Every project has this budget of its own: the one that spent most, and any other near or over it
                var byProject = _usage == null ? [] : (await _usage.GetSpendByProjectAsync(cancellationToken)).OrderByDescending(p => p.Value).ToList();
                if (byProject.Count == 0)
                    Row("Each project", 0, budget.ProjectBudgetUsd);
                foreach (var project in byProject.Where((p, i) => i == 0 || NearLimit(p.Value, budget.ProjectBudgetUsd)))
                    Row($"Project {_projects.Find(project.Key)?.Name ?? project.Key}", project.Value, budget.ProjectBudgetUsd);
            }

            if (budget.TaskBudgetUsd > 0)
                sb.AppendLine($"\nEach task's budget is ${budget.TaskBudgetUsd:F2}: agents are told of it, it is never enforced.");
            return sb.ToString();

            async Task<double> SpentAsync(DateTime from, DateTime to) =>
                _usage == null ? 0 : await _usage.GetTotalSpendAsync(from, to, ct: cancellationToken);

            bool NearLimit(double spent, double limit) => spent >= limit * (budget.WarningThresholdPercent / 100.0);

            void Row(string name, double spent, double limit) => sb.AppendLine(
                $"| {name} | {(spent >= limit ? "EXCEEDED" : NearLimit(spent, limit) ? "Warning" : "OK")} | ${spent:F4} | ${limit:F2} | ${Math.Max(0, limit - spent):F4} |");
        }

        private string ExecuteRateLimits()
        {
            if (_rateLimiter == null)
                return "Rate limiting is not enabled.";

            var statuses = _rateLimiter.GetAllStatuses();
            if (statuses.Count == 0)
                return _config.RateLimiting.Enabled ? "No rate limit configurations found." : "Rate limiting is not enabled.";

            var sb = new StringBuilder();
            sb.AppendLine("# Rate Limit Status\n");
            if (!_config.RateLimiting.Enabled)
                sb.AppendLine("**Rate limiting is off** (`KoboldLair.RateLimiting.Enabled`): the limits below are configured but not enforced, and nothing is counted.\n");

            foreach (var (provider, status) in statuses)
            {
                sb.AppendLine($"### {provider}");
                if (status.RequestsPerMinuteLimit > 0)
                    sb.AppendLine($"- RPM: {status.RequestsThisMinute}/{status.RequestsPerMinuteLimit}");
                if (status.TokensPerMinuteLimit > 0)
                    sb.AppendLine($"- TPM: {status.TokensThisMinute:N0}/{status.TokensPerMinuteLimit:N0}");
                if (status.RequestsPerDayLimit > 0)
                    sb.AppendLine($"- RPD: {status.RequestsToday}/{status.RequestsPerDayLimit}");
                if (status.TokensPerDayLimit > 0)
                    sb.AppendLine($"- TPD: {status.TokensToday:N0}/{status.TokensPerDayLimit:N0}");
                sb.AppendLine();
            }

            return sb.ToString();
        }
    }
}
