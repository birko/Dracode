using Birko.Data.Models;
using Birko.Data.SQL.Attributes;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// Database entity for LLM API usage records.
    /// Tracks token usage and estimated cost per API call.
    /// </summary>
    [Table("usage_records")]
    public class UsageRecordEntity : AbstractDatabaseLogModel
    {
        [RequiredField]
        [MaxLengthField(50)]
        public string Provider { get; set; } = "";

        [MaxLengthField(100)]
        public string Model { get; set; } = "";

        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int TotalTokens { get; set; }

        /// <summary>
        /// Estimated cost in USD based on configured pricing
        /// </summary>
        public double EstimatedCostUsd { get; set; }

        [MaxLengthField(36)]
        public string? ProjectId { get; set; }

        [MaxLengthField(36)]
        public string? TaskId { get; set; }

        [MaxLengthField(50)]
        public string? AgentType { get; set; }

        [MaxLengthField(100)]
        public string? CallerContext { get; set; }

        [UtcField]
        public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as UsageRecordEntity ?? new UsageRecordEntity();
            base.CopyTo(target);
            target.Provider = Provider;
            target.Model = Model;
            target.PromptTokens = PromptTokens;
            target.CompletionTokens = CompletionTokens;
            target.TotalTokens = TotalTokens;
            target.EstimatedCostUsd = EstimatedCostUsd;
            target.ProjectId = ProjectId;
            target.TaskId = TaskId;
            target.AgentType = AgentType;
            target.CallerContext = CallerContext;
            target.RecordedAt = RecordedAt;
            return target;
        }

        public override void LoadFrom(IGuidEntity data)
        {
            base.LoadFrom(data);
        }
    }
}
