using System.Globalization;
using Birko.AI.Resilience.Configuration;
using Birko.AI.Resilience.Services;

namespace DraCode.KoboldLair.Services
{
    /// <summary>A task's real spend against a budget (TASK-027): what the task used and the budget it is measured by.</summary>
    /// <param name="Scope">"task" when measured by <c>TaskBudgetUsd</c> (or by no budget), "project's remaining" by what the project's budget had left.</param>
    public sealed record SpendSnapshot(double SpentUsd, double BudgetUsd, string Scope)
    {
        /// <summary>The share of the budget used, 0–100+; 0 with no budget.</summary>
        public double UsedPercent => BudgetUsd > 0 ? SpentUsd / BudgetUsd * 100 : 0;

        /// <summary>One line for the Kobold: what it spent of what.</summary>
        public string Describe(int progressPercent) => BudgetUsd > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"{Scope} budget {UsedPercent:F0}% used (${SpentUsd:F2} of ${BudgetUsd:F2}) at {progressPercent}% progress")
            : string.Create(CultureInfo.InvariantCulture, $"${SpentUsd:F2} spent on this task (no {Scope} budget)");
    }

    /// <summary>Whether spend runs ahead of progress, and the evidence to escalate with (TASK-027).</summary>
    public sealed record SpendPressure(bool IsAhead, string Evidence)
    {
        /// <summary>A budget this used, or more, while progress is under half the used share, is spend ahead of progress.</summary>
        public const double PressurePercent = 80;

        public static SpendPressure Assess(SpendSnapshot spend, int progressPercent)
        {
            var ahead = spend.UsedPercent >= PressurePercent && progressPercent < spend.UsedPercent / 2;
            return new SpendPressure(ahead, spend.Describe(progressPercent));
        }
    }

    /// <summary>A task's spend measured against the budget that applies to it (TASK-027).</summary>
    public static class TaskSpend
    {
        /// <summary>
        /// Measures what the task spent since <paramref name="baselineUsd"/> (its spend when last reshaped) by
        /// <c>TaskBudgetUsd</c> when set; else by what the project's budget had left for it (the budget less everything
        /// else the project spent, the task's own spend before the baseline included); else by no budget.
        /// </summary>
        public static SpendSnapshot Measure(double taskSpentUsd, double projectSpentUsd, BudgetConfiguration budget,
            double baselineUsd = 0)
        {
            taskSpentUsd = Math.Max(0, taskSpentUsd - baselineUsd);
            if (budget.TaskBudgetUsd > 0)
                return new SpendSnapshot(taskSpentUsd, budget.TaskBudgetUsd, "task");
            if (budget.ProjectBudgetUsd > 0)
            {
                var left = Math.Max(0, budget.ProjectBudgetUsd - Math.Max(0, projectSpentUsd - taskSpentUsd));
                return new SpendSnapshot(taskSpentUsd, left, "project's remaining");
            }
            return new SpendSnapshot(taskSpentUsd, 0, "task");
        }

        /// <summary>Reads the task's and the project's spend from the cost tracker and measures them from the baseline.</summary>
        public static async Task<SpendSnapshot> ReadAsync(CostTrackingService tracker, BudgetConfiguration budget,
            string projectId, string taskId, double baselineUsd = 0, CancellationToken ct = default)
        {
            var task = await tracker.GetTaskSpendAsync(projectId, taskId, ct);
            var project = budget.TaskBudgetUsd > 0 || budget.ProjectBudgetUsd <= 0
                ? 0
                : (await tracker.GetProjectUsageAsync(projectId, DateTime.MinValue, DateTime.UtcNow, ct))?.TotalCostUsd ?? 0;
            return Measure(task, project, budget, baselineUsd);
        }
    }
}
