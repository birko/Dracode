using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;
using Birko.Data.ViewModels;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// Database entity for Project. Flat structure suitable for SQL storage.
    /// Complex nested objects (Paths, Agents, Security, etc.) are stored as JSON text columns.
    /// </summary>
    [Schema.Table("projects")]
    public class ProjectEntity : AbstractDatabaseLogModel
    {
        // Core fields - frequently queried, stored as columns
        [RequiredField]
        [MaxLengthField(36)]
        public string ProjectId { get; set; } = "";

        [RequiredField]
        [MaxLengthField(255)]
        public string Name { get; set; } = "";

        /// <summary>
        /// Owner key — the stable `sub` of the caller who created the project (FEATURE-019 D9).
        /// Logical reference to <c>users.Sub</c>; Birko.Data.SQL emits no FK constraints.
        /// </summary>
        [MaxLengthField(256)]
        [IndexedField("ix_projects_owner_id")]
        public string OwnerId { get; set; } = "";

        [RequiredField]
        public int Status { get; set; } = 0;

        [RequiredField]
        public int ExecutionState { get; set; } = 0;

        public int VerificationStatus { get; set; } = 0;

        /// <summary>The lifecycle layer switch (TASK-211); an older table gains the column, off for every row.</summary>
        public bool LifecycleEnabled { get; set; }

        /// <summary>Whether KoboldLair commits its lifecycle files (TASK-213).</summary>
        public bool LifecycleCommits { get; set; }

        // Timestamps - stored as columns for query efficiency
        [UtcField]
        public DateTime? ProjectCreatedAt { get; set; }
        [UtcField]
        public DateTime? ProjectUpdatedAt { get; set; }
        [UtcField]
        public DateTime? AnalyzedAt { get; set; }
        [UtcField]
        public DateTime? LastProcessedAt { get; set; }
        [UtcField]
        public DateTime? VerificationStartedAt { get; set; }
        [UtcField]
        public DateTime? VerificationCompletedAt { get; set; }

        // Tracking - frequently accessed fields as columns
        [MaxLengthField(64)]
        public string? LastProcessedContentHash { get; set; }
        [MaxLengthField(36)]
        public string? SpecificationId { get; set; }
        [MaxLengthField(36)]
        public string? WyvernId { get; set; }
        public string? ErrorMessage { get; set; }

        // Complex objects stored as JSON text
        public string PathsJson { get; set; } = "{}";
        public string PendingAreasJson { get; set; } = "[]";
        public string AgentsJson { get; set; } = "{}";
        public string SecurityJson { get; set; } = "{}";

        /// <summary>The public preview (TASK-143) as JSON, null while unpublished; an older table gains the column.</summary>
        public string? PreviewJson { get; set; }

        /// <summary>The decision-gate overrides (TASK-023) as JSON, null when none; an older table gains the column.</summary>
        public string? DecisionGateJson { get; set; }
        public string VerificationReport { get; set; } = "";
        public string VerificationChecksJson { get; set; } = "[]";
        public string ExternalReferencesJson { get; set; } = "[]";
        public string MetadataJson { get; set; } = "{}";

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as ProjectEntity ?? new ProjectEntity();
            base.CopyTo(target);
            target.ProjectId = ProjectId;
            target.Name = Name;
            target.OwnerId = OwnerId;
            target.Status = Status;
            target.ExecutionState = ExecutionState;
            target.VerificationStatus = VerificationStatus;
            target.LifecycleEnabled = LifecycleEnabled;
            target.LifecycleCommits = LifecycleCommits;
            target.ProjectCreatedAt = ProjectCreatedAt;
            target.ProjectUpdatedAt = ProjectUpdatedAt;
            target.AnalyzedAt = AnalyzedAt;
            target.LastProcessedAt = LastProcessedAt;
            target.VerificationStartedAt = VerificationStartedAt;
            target.VerificationCompletedAt = VerificationCompletedAt;
            target.LastProcessedContentHash = LastProcessedContentHash;
            target.SpecificationId = SpecificationId;
            target.WyvernId = WyvernId;
            target.ErrorMessage = ErrorMessage;
            target.PathsJson = PathsJson;
            target.PendingAreasJson = PendingAreasJson;
            target.AgentsJson = AgentsJson;
            target.SecurityJson = SecurityJson;
            target.PreviewJson = PreviewJson;
            target.DecisionGateJson = DecisionGateJson;
            target.VerificationReport = VerificationReport;
            target.VerificationChecksJson = VerificationChecksJson;
            target.ExternalReferencesJson = ExternalReferencesJson;
            target.MetadataJson = MetadataJson;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
