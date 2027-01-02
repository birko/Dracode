using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// Database entity for KoboldImplementationPlan.
    /// Core fields as columns, complex data (steps, reflections, escalations) as JSON.
    /// </summary>
    [Schema.Table("plans")]
    public class PlanEntity : AbstractDatabaseLogModel
    {
        /// <summary>The lengths of the text columns, which hold a text cut to fit (<see cref="Fit"/>).</summary>
        public const int FilenameLength = 100, DescriptionLength = 500, FeatureNameLength = 200;

        [RequiredField]
        [MaxLengthField(36)]
        public string TaskId { get; set; } = "";

        [RequiredField]
        [MaxLengthField(36)]
        public string ProjectId { get; set; } = "";

        [MaxLengthField(FilenameLength)]
        public string? PlanFilename { get; set; }

        [MaxLengthField(DescriptionLength)]
        public string TaskDescription { get; set; } = "";

        /// <summary>
        /// 0=Planning, 1=Ready, 2=InProgress, 3=Completed, 4=Failed
        /// </summary>
        public int Status { get; set; } = 0;

        public int CurrentStepIndex { get; set; } = 0;

        public string? ErrorMessage { get; set; }

        public int SpecificationVersion { get; set; } = 1;

        [MaxLengthField(64)]
        public string? SpecificationContentHash { get; set; }

        [MaxLengthField(36)]
        public string? FeatureId { get; set; }

        [MaxLengthField(FeatureNameLength)]
        public string? FeatureName { get; set; }

        [UtcField]
        public DateTime PlanCreatedAt { get; set; } = DateTime.UtcNow;
        [UtcField]
        public DateTime PlanUpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Full plan data serialized as JSON (steps, reflections, escalations, etc.)
        /// </summary>
        public string PlanDataJson { get; set; } = "{}";

        /// <summary>
        /// A text cut to its column: PostgreSQL refuses a longer one, and the plan with it (TASK-403). Nothing is lost, as
        /// <see cref="PlanDataJson"/> holds the whole plan and is what a load reads. Never cut inside a surrogate pair.
        /// </summary>
        public static string? Fit(string? text, int length) =>
            text == null || text.Length <= length ? text
            : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as PlanEntity ?? new PlanEntity();
            base.CopyTo(target);
            target.TaskId = TaskId;
            target.ProjectId = ProjectId;
            target.PlanFilename = PlanFilename;
            target.TaskDescription = TaskDescription;
            target.Status = Status;
            target.CurrentStepIndex = CurrentStepIndex;
            target.ErrorMessage = ErrorMessage;
            target.SpecificationVersion = SpecificationVersion;
            target.SpecificationContentHash = SpecificationContentHash;
            target.FeatureId = FeatureId;
            target.FeatureName = FeatureName;
            target.PlanCreatedAt = PlanCreatedAt;
            target.PlanUpdatedAt = PlanUpdatedAt;
            target.PlanDataJson = PlanDataJson;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
