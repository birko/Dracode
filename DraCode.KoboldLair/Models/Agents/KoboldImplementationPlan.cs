using Birko.AI.Orchestration.Models;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// A Kobold task's implementation plan: Birko's <see cref="ImplementationPlan"/> plus the KoboldLair context it is
    /// stored and resumed with (TASK-126). Plans written before the move to Birko load through
    /// <see cref="Services.LegacyPlanJson.Upgrade"/>.
    /// </summary>
    public class KoboldImplementationPlan : ImplementationPlan
    {
        /// <summary>
        /// Human-readable filename for this plan (without extension), generated from the task description with a
        /// uniqueness suffix. Example: "frontend-1-user-authentication-a7f3".
        /// </summary>
        public string? PlanFilename { get; set; }

        /// <summary>Name of the specification feature this task implements.</summary>
        public string? FeatureName { get; set; }

        /// <summary>Description of that feature, from the specification.</summary>
        public string? FeatureDescription { get; set; }

        /// <summary>Specification version when this plan was created — detects specification drift during execution.</summary>
        public int SpecificationVersion { get; set; } = 1;

        /// <summary>Specification content hash when this plan was created.</summary>
        public string SpecificationContentHash { get; set; } = string.Empty;

        /// <summary>The parts of the specification relevant to this task, condensed to its scope.</summary>
        public string? SpecificationContext { get; set; }

        /// <summary>
        /// What Drake told the task about each escalation it resolved by revising this plan (TASK-026, FEATURE-032), oldest
        /// first. A fresh run hears them all in its first prompt; a resumed run hears those its restored conversation lacks.
        /// </summary>
        public List<ResolutionNote> ResolutionNotes { get; set; } = new();

        /// <summary>
        /// The steps (1-based) the coherence check revised (TASK-028): never revised by it again, so a second contradiction
        /// escalates instead of oscillating. Cleared when the whole remaining plan is revised, which renumbers the steps.
        /// </summary>
        public List<int> CoherenceRevisedSteps { get; set; } = new();

        /// <summary>
        /// When the remaining plan was last revised as a whole, null when it never was. A reflection made before it names a
        /// step by a number that now belongs to another one (TASK-389).
        /// </summary>
        public DateTime? RevisedAt { get; set; }

        /// <summary>
        /// The reflections on the plan as it now stands: those made since its last revision. An older one says nothing
        /// about whether the revised steps are stuck.
        /// </summary>
        public IEnumerable<ReflectionEntry> ReflectionsSinceRevision() =>
            RevisedAt is { } revised ? Reflections.Where(r => r.Timestamp >= revised) : Reflections;

        /// <summary>The remaining plan was revised and its steps renumbered: what was kept by step number is over.</summary>
        public void StepsRenumbered()
        {
            CoherenceRevisedSteps.Clear();
            RevisedAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Moves the plan on from the step just finished (TASK-391): to the next open step, else to an open one before it, else
        /// to one that failed or was not done because another failed, which the model may still do; past the end when every
        /// step succeeded. Steps finished out of order are passed over: moving one position on restarted them. A parallel batch
        /// moves among its own steps only, past the end once they are done (TASK-402).
        /// </summary>
        public void MoveToNextOpenStep()
        {
            var next = FirstOwnStep(IsOpen, CurrentStepIndex + 1);
            if (next < 0) next = FirstOwnStep(IsOpen);
            if (next < 0) next = FirstOwnStep(s => !RunOutcomePolicy.Succeeded(s));
            CurrentStepIndex = next < 0 ? Steps.Count : next;
        }

        /// <summary>Whether a step is still to be finished.</summary>
        public static bool IsOpen(ImplementationStep step) => step.Status is StepStatus.Pending or StepStatus.InProgress;

        /// <summary>
        /// Whether the step at <paramref name="position"/> (0-based) is this copy's to work on: every step, or a parallel
        /// batch's own. Its siblings' steps read as open in its copy, which is loaded before they run.
        /// </summary>
        public bool IsOwnStep(int position) => BatchSteps == null || BatchSteps.Contains(position);

        /// <summary>The position of this copy's first own step that matches, or -1.</summary>
        public int FirstOwnStep(Func<ImplementationStep, bool> matches, int from = 0)
        {
            for (var i = from; i < Steps.Count; i++)
                if (IsOwnStep(i) && matches(Steps[i])) return i;
            return -1;
        }

        /// <summary>
        /// Set on a parallel batch Kobold's copy of the plan (0-based step positions): the steps this copy owns. Saving
        /// such a copy merges those steps and its new log entries into the stored plan rather than writing the copy over
        /// it (TASK-171, FEATURE-028 D10). Never stored.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<int>? BatchSteps { get; set; }
    }

    /// <summary>One resolved escalation's note to the task (TASK-026): its text opens with the escalation's tag.</summary>
    public class ResolutionNote
    {
        public string EscalationId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
