using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// The LLM spending budgets an admin set in Settings → Budgets (TASK-163): one row, which wins over
    /// <c>KoboldLair:CostTracking:Budget</c> in appsettings. A value of 0 means no budget of that kind.
    /// </summary>
    [Schema.Table("budget_settings")]
    public class BudgetSettingsEntity : AbstractDatabaseLogModel
    {
        public double DailyBudgetUsd { get; set; }
        public double MonthlyBudgetUsd { get; set; }
        public double ProjectBudgetUsd { get; set; }
        public double WarningThresholdPercent { get; set; } = 80;

        /// <summary>A task's budget (TASK-027): what spend-aware reflection measures a task by; never enforced.</summary>
        public double TaskBudgetUsd { get; set; }

        /// <summary>Who made the last change: the caller's subject.</summary>
        [MaxLengthField(200)]
        public string? UpdatedBy { get; set; }

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as BudgetSettingsEntity ?? new BudgetSettingsEntity();
            base.CopyTo(target);
            target.DailyBudgetUsd = DailyBudgetUsd;
            target.MonthlyBudgetUsd = MonthlyBudgetUsd;
            target.ProjectBudgetUsd = ProjectBudgetUsd;
            target.WarningThresholdPercent = WarningThresholdPercent;
            target.TaskBudgetUsd = TaskBudgetUsd;
            target.UpdatedBy = UpdatedBy;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
