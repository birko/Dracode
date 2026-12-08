using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// A Kobold run's record (TASK-185), as <see cref="Services.RunRegistry"/> folds it, so the run list and a run's status
    /// survive a server restart. Written when the record changes; one row per run, found by <see cref="RunId"/>.
    /// </summary>
    [Schema.Table("runs")]
    public class RunEntity : AbstractDatabaseLogModel
    {
        [MaxLengthField(36)]
        public string RunId { get; set; } = string.Empty;

        /// <summary>The caller's subject (<c>sub</c>); empty when the run was started without an identity.</summary>
        [MaxLengthField(200)]
        public string? Owner { get; set; }

        [MaxLengthField(50)]
        public string Mode { get; set; } = string.Empty;

        [MaxLengthField(100)]
        public string? ProjectId { get; set; }

        [MaxLengthField(100)]
        public string? TaskId { get; set; }

        public string? Prompt { get; set; }

        /// <summary><see cref="Services.RunRegistry.RunState"/> as its number.</summary>
        public int State { get; set; }

        [UtcField]
        public DateTime StartedAt { get; set; }

        [UtcField]
        public DateTime? CompletedAt { get; set; }

        public int CompletedSteps { get; set; }

        public int TotalSteps { get; set; }

        public string? Summary { get; set; }

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as RunEntity ?? new RunEntity();
            base.CopyTo(target);
            target.RunId = RunId;
            target.Owner = Owner;
            target.Mode = Mode;
            target.ProjectId = ProjectId;
            target.TaskId = TaskId;
            target.Prompt = Prompt;
            target.State = State;
            target.StartedAt = StartedAt;
            target.CompletedAt = CompletedAt;
            target.CompletedSteps = CompletedSteps;
            target.TotalSteps = TotalSteps;
            target.Summary = Summary;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
