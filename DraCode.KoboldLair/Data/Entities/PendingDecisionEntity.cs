using Birko.Data.Models;
using Birko.Data.SQL.Attributes;
// .NET's [Table], which every Birko store reads; Birko's SQL one names nothing on MongoDB (TASK-247)
using Schema = System.ComponentModel.DataAnnotations.Schema;

namespace DraCode.KoboldLair.Data.Entities
{
    /// <summary>
    /// Database entity for <see cref="Models.Tasks.PendingDecision"/>. <c>TimeoutAt</c> is stored absolute so the
    /// timeout sweep is one predicate and survives a restart.
    /// </summary>
    [Schema.Table("pending_decisions")]
    public class PendingDecisionEntity : AbstractDatabaseLogModel
    {
        [RequiredField]
        [MaxLengthField(36)]
        public string DecisionId { get; set; } = "";

        [RequiredField]
        [MaxLengthField(36)]
        public string ProjectId { get; set; } = "";

        [RequiredField]
        [MaxLengthField(36)]
        public string TaskId { get; set; } = "";

        public int Disposition { get; set; }
        public int Source { get; set; }

        public string QuestionJson { get; set; } = "";
        public string? EscalationJson { get; set; }

        [UtcField]
        public DateTime DecisionCreatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>The timeout in seconds; null waits until answered.</summary>
        public long? TimeoutSeconds { get; set; }

        [UtcField]
        public DateTime? TimeoutAt { get; set; }

        public string? Resolution { get; set; }

        /// <summary>Null while unresolved; otherwise <see cref="Models.Tasks.PendingDecisionResolution"/>.</summary>
        public int? ResolutionKind { get; set; }

        [UtcField]
        public DateTime? ResolvedAt { get; set; }

        /// <summary>The chain path as a JSON array of <see cref="Models.Tasks.QuestionLevel"/> numbers; null off the chain.</summary>
        public string? PathJson { get; set; }

        /// <summary>A proposal's change (TASK-255), as JSON.</summary>
        public string? ProposalJson { get; set; }
        /// <summary>The agent level that answered (a <see cref="Models.Tasks.QuestionLevel"/> number); null for a person (TASK-208).</summary>
        public int? AnsweredBy { get; set; }
        public string? AnswerReason { get; set; }
        public string? AgentAnswer { get; set; }
        [UtcField]
        public DateTime? ReviewedAt { get; set; }
        [UtcField]
        public DateTime? RevisedAt { get; set; }

        public override AbstractModel CopyTo(AbstractModel? clone = null)
        {
            var target = clone as PendingDecisionEntity ?? new PendingDecisionEntity();
            base.CopyTo(target);
            target.DecisionId = DecisionId;
            target.ProjectId = ProjectId;
            target.TaskId = TaskId;
            target.Disposition = Disposition;
            target.Source = Source;
            target.QuestionJson = QuestionJson;
            target.EscalationJson = EscalationJson;
            target.DecisionCreatedAt = DecisionCreatedAt;
            target.TimeoutSeconds = TimeoutSeconds;
            target.TimeoutAt = TimeoutAt;
            target.Resolution = Resolution;
            target.ResolutionKind = ResolutionKind;
            target.ResolvedAt = ResolvedAt;
            target.PathJson = PathJson;
            target.ProposalJson = ProposalJson;
            target.AnsweredBy = AnsweredBy;
            target.AnswerReason = AnswerReason;
            target.AgentAnswer = AgentAnswer;
            target.ReviewedAt = ReviewedAt;
            target.RevisedAt = RevisedAt;
            return target;
        }

        public override void LoadFrom(IGuidEntity? data)
        {
            base.LoadFrom(data);
        }
    }
}
