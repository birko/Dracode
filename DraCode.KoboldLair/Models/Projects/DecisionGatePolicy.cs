using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Models.Projects
{
    /// <summary>The lowest task priority whose escalations a person decides, or <see cref="Off"/> (TASK-023).</summary>
    public enum GatePriority
    {
        Off = 0,
        Low = 1,
        Normal = 2,
        High = 3,
        Critical = 4
    }

    /// <summary>
    /// When a person, rather than the automatic route, decides (TASK-023, FEATURE-029). A project's policy overrides the
    /// server default (<c>KoboldLair:DecisionGate</c>) knob by knob: a null knob inherits, and null everywhere is the
    /// behaviour before TASK-023 (every escalation automatic, questions unlimited, nothing times out). A changed policy
    /// applies to new escalations only.
    /// </summary>
    public sealed class DecisionGatePolicy
    {
        /// <summary>A person decides escalations on tasks at this priority or above; <see cref="GatePriority.Off"/> for none.</summary>
        public GatePriority? PersonDecidesFromPriority { get; set; }

        /// <summary>A person decides an escalation whose latest reflection reports a confidence below this (1–100); 0 is off.</summary>
        public int? PersonDecidesBelowConfidence { get; set; }

        /// <summary>Whether a project's Kobolds may ask a person (<c>ask_human</c>).</summary>
        public bool? AllowAskHuman { get; set; }

        /// <summary>How many questions one task may ever ask; 0 is no cap.</summary>
        public int? MaxQuestionsPerTask { get; set; }

        /// <summary>
        /// Minutes a parked escalation (then its automatic route), a question (then "no answer, timed out") or a proposed
        /// change (then it is applied) waits; 0 waits until answered. Acceptance review cards never time out.
        /// </summary>
        public int? DecisionTimeoutMinutes { get; set; }

        /// <summary>
        /// A plan revision answering an escalation waits for a person's approval before it is applied (TASK-255); a
        /// timeout applies it.
        /// </summary>
        public bool? PlanRevisionApproval { get; set; }

        /// <summary>A task refinement answering an escalation waits for a person's approval, as a plan revision does (TASK-255).</summary>
        public bool? TaskRefinementApproval { get; set; }

        /// <summary>
        /// A copy to change and then store whole (TASK-356). Every knob is a value, so the clone shares nothing, and a knob
        /// added later comes along: a copy listing them by hand had left the two approvals out, and a change of any other
        /// knob over REST cleared them.
        /// </summary>
        public DecisionGatePolicy Copy() => (DecisionGatePolicy)MemberwiseClone();

        /// <summary>True when no knob is set.</summary>
        public bool IsEmpty => PersonDecidesFromPriority == null && PersonDecidesBelowConfidence == null && AllowAskHuman == null
                               && MaxQuestionsPerTask == null && DecisionTimeoutMinutes == null
                               && PlanRevisionApproval == null && TaskRefinementApproval == null;

        /// <summary>The policy in force: each knob from <paramref name="project"/> when set, else from <paramref name="serverDefault"/>.</summary>
        public static DecisionGatePolicy Effective(DecisionGatePolicy? project, DecisionGatePolicy? serverDefault) => new()
        {
            PersonDecidesFromPriority = project?.PersonDecidesFromPriority ?? serverDefault?.PersonDecidesFromPriority,
            PersonDecidesBelowConfidence = project?.PersonDecidesBelowConfidence ?? serverDefault?.PersonDecidesBelowConfidence,
            AllowAskHuman = project?.AllowAskHuman ?? serverDefault?.AllowAskHuman,
            MaxQuestionsPerTask = project?.MaxQuestionsPerTask ?? serverDefault?.MaxQuestionsPerTask,
            DecisionTimeoutMinutes = project?.DecisionTimeoutMinutes ?? serverDefault?.DecisionTimeoutMinutes,
            PlanRevisionApproval = project?.PlanRevisionApproval ?? serverDefault?.PlanRevisionApproval,
            TaskRefinementApproval = project?.TaskRefinementApproval ?? serverDefault?.TaskRefinementApproval,
        };

        /// <summary>The wait before a parked escalation or a question times out; null to wait until answered.</summary>
        public TimeSpan? Timeout => DecisionTimeoutMinutes is > 0 and var minutes ? TimeSpan.FromMinutes(minutes) : null;

        /// <summary>Whether a person decides an escalation on a task of <paramref name="priority"/>.</summary>
        public bool PersonDecidesFor(TaskPriority priority) =>
            PersonDecidesFromPriority is { } from && from != GatePriority.Off && (int)priority + 1 >= (int)from;
    }
}
