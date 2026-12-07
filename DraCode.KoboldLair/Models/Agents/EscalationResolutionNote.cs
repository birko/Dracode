using System.Text;
using Birko.AI.Orchestration.Models;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// Writes what a Kobold hears when Drake resolved its escalation by revising its plan (TASK-026, FEATURE-032 D1): the
    /// escalation, the steps kept as done, the steps now remaining, and what not to retry. The text opens with the
    /// escalation's tag, by which a resumed conversation is checked for it.
    /// </summary>
    public static class EscalationResolutionNote
    {
        private const int MaxStepsListed = 12;

        public static string TagFor(string escalationId) => $"[Escalation resolved — {escalationId}]";

        public static ResolutionNote ForRevision(EscalationAlert alert, ImplementationPlan revised)
        {
            var text = new StringBuilder();
            text.Append(TagFor(alert.Id))
                .Append($" Drake handled your escalation ({alert.Type}: {alert.Summary}) by revising your plan.\n")
                .Append(DescribeSteps(revised, "Your remaining steps are now:"));

            var blocker = alert.ReflectionHistory.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Blockers))?.Blockers;
            text.Append($"Do not retry the approach you escalated about ({blocker ?? alert.Summary}): follow the revised steps.");
            return new ResolutionNote { EscalationId = alert.Id, Text = text.ToString() };
        }

        /// <summary>A revised plan's steps: those kept as done, then those left under <paramref name="remainingHeading"/>.</summary>
        public static string DescribeSteps(ImplementationPlan revised, string remainingHeading)
        {
            var text = new StringBuilder();
            var steps = revised.Steps.Select((step, i) => (Number: i + 1, Step: step)).ToList();
            var kept = steps.Where(s => s.Step.Status is StepStatus.Completed or StepStatus.Skipped).ToList();
            text.Append(kept.Count == 0
                ? "No step was kept as done.\n"
                : "Kept as done: " + string.Join(", ", kept.Select(s => $"step {s.Number} ({s.Step.Title})")) + ".\n");

            var remaining = steps.Except(kept).ToList();
            if (remaining.Count > 0)
            {
                text.Append(remainingHeading).Append('\n');
                foreach (var (number, step) in remaining.Take(MaxStepsListed))
                    text.Append($"{number}. {step.Title}\n");
                if (remaining.Count > MaxStepsListed)
                    text.Append($"… and {remaining.Count - MaxStepsListed} more.\n");
            }
            return text.ToString();
        }

        /// <summary>
        /// The note for an escalation Wyvern refined (TASK-257): <paramref name="what"/> says what was done to the task,
        /// ending without a full stop.
        /// </summary>
        public static ResolutionNote ForRefinement(EscalationAlert alert, string what, string reason)
        {
            var blocker = alert.ReflectionHistory.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Blockers))?.Blockers;
            var text = $"{TagFor(alert.Id)} Drake handled your escalation ({alert.Type}: {alert.Summary}) through Wyvern: {what}.\n"
                       + $"Wyvern's reason: {reason}\n"
                       + $"Do not retry the approach you escalated about ({blocker ?? alert.Summary}): work the task as it now reads.";
            return new ResolutionNote { EscalationId = alert.Id, Text = text };
        }

        /// <summary>
        /// The briefing for the agent that takes a task over after another escalated that it was the wrong type of agent
        /// (TASK-258, FEATURE-032 D4): who tried, the steps it finished, the files those steps touched, and its blocker.
        /// </summary>
        public static ResolutionNote ForReassignment(EscalationAlert alert, string previousType, string nextType,
            string why, ImplementationPlan? previousPlan)
        {
            var text = new StringBuilder();
            text.Append(TagFor(alert.Id))
                .Append($" This task was handed to you, a {nextType} agent ({why}), after a {previousType} agent escalated that ")
                .Append($"it was the wrong type of agent for it: {alert.Summary}\n");

            var finished = previousPlan?.Steps.Where(s => s.Status == StepStatus.Completed).ToList() ?? [];
            if (finished.Count == 0)
                text.Append("It finished no step.\n");
            else
            {
                text.Append("It finished: " + string.Join("; ", finished.Take(MaxStepsListed).Select(s => s.Title)) + ".\n");
                var files = finished.SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
                if (files.Count > 0)
                    text.Append($"Files it wrote: {string.Join(", ", files)}. They are in the workspace: read them, and keep "
                                + "what is right rather than starting over.\n");
            }

            var blocker = alert.ReflectionHistory.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Blockers))?.Blockers;
            text.Append($"Where it got stuck: {blocker ?? alert.Summary}");
            return new ResolutionNote { EscalationId = alert.Id, Text = text.ToString() };
        }

        /// <summary>The notes as one block for a prompt, oldest first.</summary>
        public static string Compose(IEnumerable<ResolutionNote> notes) => string.Join("\n\n", notes.Select(n => n.Text));
    }
}
