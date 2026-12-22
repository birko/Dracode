using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>How a Kobold's run ended, as the task sees it.</summary>
    public enum RunVerdictKind
    {
        /// <summary>The work is finished: every plan step completed, or a run without a plan that the model ended.</summary>
        Done,

        /// <summary>The run failed; <see cref="RunVerdict.Error"/> says why.</summary>
        Failed,

        /// <summary>The plan has steps still open: the Kobold stays Working, and the next run resumes the plan.</summary>
        Incomplete,

        /// <summary>The task waits on a person: neither finished nor failed.</summary>
        Parked,
    }

    /// <summary>A run's verdict, with the error a <see cref="RunVerdictKind.Failed"/> one carries.</summary>
    public sealed record RunVerdict(RunVerdictKind Kind, string? Error = null)
    {
        public static readonly RunVerdict Done = new(RunVerdictKind.Done);
        public static readonly RunVerdict Incomplete = new(RunVerdictKind.Incomplete);
        public static readonly RunVerdict Parked = new(RunVerdictKind.Parked);
        public static RunVerdict Failed(string error) => new(RunVerdictKind.Failed, error);
    }

    /// <summary>
    /// The one place that decides how a Kobold's run ended, for all three run paths (TASK-282, CR-2..CR-4). It reads how
    /// the run stopped (Birko's <see cref="AgentRunOutcome"/>) and the plan's steps, never words in the model's reply.
    /// </summary>
    public static class RunOutcomePolicy
    {
        /// <summary>
        /// What a task's error says when its conversation outgrew the model (TASK-327): a permanent failure, as the same
        /// request fails the same way, so it names what to change.
        /// </summary>
        public const string ContextWindowExceededNote =
            "the conversation is longer than the model's context window (ContextWindowExceeded), so it is not retried as it is; "
            + "give the model its context window (the provider's model settings, or Limits:DefaultContextWindowTokens) so a "
            + "run's conversation is cut to fit";

        /// <param name="outcome">How the agent run ended; null when it was cancelled (a shutdown) and no outcome came back.</param>
        /// <param name="detail">The run's own note: the LLM error message, or a hook's stop reason.</param>
        /// <param name="stopReason">The model's stop reason for the turn that ended the run.</param>
        /// <param name="plan">The run's plan; null for a run without one.</param>
        /// <param name="parked">Whether the task waits on a person.</param>
        /// <param name="conversation">The run's conversation, read only to see whether a run without a plan did anything.</param>
        /// <param name="failure">The provider's classification of a failed model call, when there was one.</param>
        public static RunVerdict Decide(
            AgentRunOutcome? outcome,
            string? detail,
            string? stopReason,
            ImplementationPlan? plan,
            bool parked,
            IReadOnlyList<Message> conversation,
            LlmFailure? failure = null)
        {
            if (parked)
                return RunVerdict.Parked;

            switch (outcome)
            {
                case AgentRunOutcome.LlmFailed when failure?.Kind == LlmFailureKind.ContextWindowExceeded:
                    return RunVerdict.Failed($"Error: LLM request failed: {ContextWindowExceededNote}: {detail ?? "Unknown LLM error"}");
                case AgentRunOutcome.LlmFailed:
                    return RunVerdict.Failed($"Error: LLM request failed: {detail ?? "Unknown LLM error"}");
                case AgentRunOutcome.NotConfigured:
                    return RunVerdict.Failed(
                        $"Error: The provider is not properly configured{(string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}")}");
            }

            return plan != null ? FromPlan(plan) : WithoutPlan(outcome, detail, stopReason, conversation);
        }

        /// <summary>
        /// A plan is done only when every step completed, or was skipped for a reason of its own. A failed step, or one
        /// skipped because a step it depends on failed, fails the run; an open step leaves it to resume.
        /// </summary>
        public static RunVerdict FromPlan(ImplementationPlan plan)
        {
            var failed = plan.Steps.Where(s => s.Status == StepStatus.Failed).ToList();
            var blocked = plan.Steps.Where(SkippedForAFailure).ToList();
            if (failed.Count > 0 || blocked.Count > 0)
            {
                var lines = failed.Select(s => $"Step {s.Index} ({s.Title}) failed: {s.ErrorMessage ?? "no reason given"}")
                    .Concat(blocked.Select(s => $"Step {s.Index} ({s.Title}) was not done: {s.Output}"));
                return RunVerdict.Failed("Plan steps did not succeed. " + string.Join(" ", lines));
            }

            return plan.Steps.Any(s => s.Status is StepStatus.Pending or StepStatus.InProgress)
                ? RunVerdict.Incomplete
                : RunVerdict.Done;
        }

        /// <summary>A step skipped because a step it depends on failed (<c>update_plan_step</c>'s mark).</summary>
        public static bool SkippedForAFailure(ImplementationStep step) =>
            step.Status == StepStatus.Skipped
            && step.Output?.StartsWith(PlanCoherence.BlockedPrefix, StringComparison.Ordinal) == true;

        /// <summary>Whether a step counts as finished well: completed, or skipped for a reason other than a failure.</summary>
        public static bool Succeeded(ImplementationStep step) =>
            step.Status == StepStatus.Completed || step.Status == StepStatus.Skipped && !SkippedForAFailure(step);

        private static RunVerdict WithoutPlan(AgentRunOutcome? outcome, string? detail, string? stopReason,
            IReadOnlyList<Message> conversation) => outcome switch
        {
            AgentRunOutcome.Completed when DidSomething(conversation) => RunVerdict.Done,
            AgentRunOutcome.Completed => RunVerdict.Failed("The model ended its turn with an empty reply and did no work."),
            AgentRunOutcome.MaxIterationsReached =>
                RunVerdict.Failed("The run used all its iterations while the model was still working, so the task is unfinished."),
            AgentRunOutcome.Truncated =>
                RunVerdict.Failed("The model's reply was cut off at its output limit before it finished."),
            AgentRunOutcome.MissingToolCall => RunVerdict.Failed("The model stopped to call a tool but sent no tool call."),
            AgentRunOutcome.StoppedByHook => RunVerdict.Failed($"The run was stopped before it finished: {detail ?? "no reason given"}"),
            AgentRunOutcome.UnexpectedStop => RunVerdict.Failed($"The model stopped unexpectedly ({stopReason ?? "no stop reason"})."),
            // Cancelled with no outcome: a shutdown, never a finished task
            _ => RunVerdict.Incomplete,
        };

        /// <summary>Whether the model called a tool, or its last reply says something.</summary>
        private static bool DidSomething(IReadOnlyList<Message> conversation)
        {
            var replies = conversation.Where(m => m.Role == "assistant").ToList();
            if (replies.Any(m => Blocks(m).Any(b => b.Type == "tool_use")))
                return true;
            var last = replies.LastOrDefault();
            return last != null && (last.Content is string text
                ? !string.IsNullOrWhiteSpace(text)
                : Blocks(last).Any(b => b.Type == "text" && !string.IsNullOrWhiteSpace(b.Text)));
        }

        private static IEnumerable<ContentBlock> Blocks(Message message) =>
            message.Content as IEnumerable<ContentBlock> ?? [];
    }
}
