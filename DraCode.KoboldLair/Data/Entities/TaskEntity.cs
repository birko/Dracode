using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;
using Birko.Data.ViewModels;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// Database entity for TaskRecord. Flat structure suitable for SQL storage.
    /// List fields (Dependencies, OutputFiles) stored as JSON text columns.
    /// </summary>
    [Schema.Table("tasks")]
    public class TaskEntity : AbstractDatabaseLogModel
    {
        [RequiredField]
        [MaxLengthField(36)]
        public string TaskId { get; set; } = "";

        [RequiredField]
        public string TaskDescription { get; set; } = "";

        [RequiredField]
        [MaxLengthField(50)]
        public string AssignedAgent { get; set; } = "";

        [MaxLengthField(36)]
        public string? ProjectId { get; set; }

        [MaxLengthField(50)]
        public string? AreaName { get; set; }

        [RequiredField]
        public int Status { get; set; } = 0;

        [RequiredField]
        public int Priority { get; set; } = 1;

        [UtcField]
        public DateTime TaskCreatedAt { get; set; } = DateTime.UtcNow;
        [UtcField]
        public DateTime? TaskUpdatedAt { get; set; }

        public string? ErrorMessage { get; set; }
        [MaxLengthField(20)]
        public string? ErrorCategory { get; set; }

        public int SpecificationVersion { get; set; } = 1;
        [MaxLengthField(64)]
        public string? SpecificationContentHash { get; set; }

        [MaxLengthField(40)]
        public string? CommitSha { get; set; }
        [MaxLengthField(36)]
        public string? FeatureId { get; set; }

        // Retry tracking
        public int RetryCount { get; set; } = 0;
        [UtcField]
        public DateTime? LastRetryAttempt { get; set; }
        public int AcceptanceAttempts { get; set; } = 0;
        public int AutomaticAttempts { get; set; } = 0;
        [MaxLengthField(36)]
        public string? FixesTaskId { get; set; }
        [MaxLengthField(40)]
        public string? FixKind { get; set; }
        [UtcField]
        public DateTime? NextRetryAt { get; set; }

        [MaxLengthField(50)]
        public string? Provider { get; set; }

        /// <summary>The task's full description (TASK-268); null: not looked up yet.</summary>
        public string? Description { get; set; }

        /// <summary>What the finished task leaves for the tasks that depend on it (TASK-274).</summary>
        public string? HandoffNote { get; set; }

        public bool CommitFailed { get; set; }

        /// <summary>What the task had spent when last reshaped (TASK-027).</summary>
        public double SpendBaselineUsd { get; set; }

        // List fields stored as JSON
        public string DependenciesJson { get; set; } = "[]";
        public string TriedAgentTypesJson { get; set; } = "[]";
        public string AttemptHistoryJson { get; set; } = "[]";
        public string OutputFilesJson { get; set; } = "[]";

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as TaskEntity ?? new TaskEntity();
            base.CopyTo(target);
            target.TaskId = TaskId;
            target.TaskDescription = TaskDescription;
            target.AssignedAgent = AssignedAgent;
            target.ProjectId = ProjectId;
            target.AreaName = AreaName;
            target.Status = Status;
            target.Priority = Priority;
            target.TaskCreatedAt = TaskCreatedAt;
            target.TaskUpdatedAt = TaskUpdatedAt;
            target.ErrorMessage = ErrorMessage;
            target.ErrorCategory = ErrorCategory;
            target.SpecificationVersion = SpecificationVersion;
            target.SpecificationContentHash = SpecificationContentHash;
            target.CommitSha = CommitSha;
            target.FeatureId = FeatureId;
            target.RetryCount = RetryCount;
            target.AcceptanceAttempts = AcceptanceAttempts;
            target.AutomaticAttempts = AutomaticAttempts;
            target.AttemptHistoryJson = AttemptHistoryJson;
            target.FixesTaskId = FixesTaskId;
            target.FixKind = FixKind;
            target.LastRetryAttempt = LastRetryAttempt;
            target.NextRetryAt = NextRetryAt;
            target.Provider = Provider;
            target.Description = Description;
            target.HandoffNote = HandoffNote;
            target.CommitFailed = CommitFailed;
            target.DependenciesJson = DependenciesJson;
            target.TriedAgentTypesJson = TriedAgentTypesJson;
            target.SpendBaselineUsd = SpendBaselineUsd;
            target.OutputFilesJson = OutputFilesJson;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
