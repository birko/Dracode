using Birko.AI.Agents;
using Birko.AI.Models;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// How a plan run picks up where an earlier one stopped (TASK-333, CR-43): which saved conversation it resumes, what
    /// it is told on resuming, what a stopped run saves, and when a checkpoint that broke its resume is dropped. Moved
    /// out of <see cref="Kobold"/>, whose plan run calls it.
    /// </summary>
    internal sealed class PlanResume
    {
        private readonly Kobold _kobold;
        private readonly KoboldPlanService? _plans;

        internal PlanResume(Kobold kobold, KoboldPlanService? plans)
        {
            _kobold = kobold;
            _plans = plans;
        }

        private string ShortId => _kobold.Id.ToString()[..8];

        /// <summary>
        /// The saved conversation to resume from, when one fits the plan and the plan is past its first step — or a
        /// person's answer is waiting, since a question asked on the first step must resume the turn that asked it.
        /// </summary>
        internal async Task<TaskConversationCheckpoint?> LoadAsync()
        {
            var plan = _kobold.ImplementationPlan!;
            var projectId = _kobold.ProjectId;
            var taskId = _kobold.TaskId;
            // An answer passed on from a task this one depends on resumes nothing: this task never asked (TASK-175)
            if ((plan.CurrentStepIndex == 0 && !_kobold.HumanAnswers.Any(a => a.FromTask == null)) || _plans == null
                || string.IsNullOrEmpty(projectId) || !taskId.HasValue)
                return null;

            var checkpoint = await _plans.LoadConversationCheckpointAsync(projectId, taskId.Value.ToString());
            if (checkpoint == null)
                return null;

            // A parallel batch's conversation is resumed only by a batch working the same steps (TASK-171, D10)
            if (!(checkpoint.BatchSteps ?? []).SequenceEqual(plan.BatchSteps ?? []))
                return null;

            // Just past the last step is a finished plan whose last turn asked a person (D11)
            if (checkpoint.StepIndex <= plan.Steps.Count)
                return checkpoint;

            _kobold.Logger?.LogWarning(
                "Kobold {KoboldId}: Checkpoint step index {CheckpointStep} exceeds plan size {PlanSize}. Discarding stale checkpoint.",
                ShortId, checkpoint.StepIndex, plan.Steps.Count);
            await _plans.DeleteConversationCheckpointAsync(projectId, taskId.Value.ToString());
            return null;
        }

        /// <summary>
        /// What a resumed run is told after its restored conversation: the answers and revision notes it has not heard
        /// (each once, by its tag), the current specification when it changed (TASK-320), and where to go on: after a
        /// person's answer, after a plan revision (TASK-267), or after a restart. <c>NewAnswers</c> counts the answers.
        /// </summary>
        internal (string Message, int NewAnswers) Message(TaskConversationCheckpoint checkpoint, List<Message> restored, int resumeStepIndex)
        {
            var plan = _kobold.ImplementationPlan!;
            var undelivered = _kobold.HumanAnswers.Where(a => !HoldsTag(restored, a.Tag)).ToList();
            var unheardNotes = plan.ResolutionNotes
                .Where(n => !HoldsTag(restored, EscalationResolutionNote.TagFor(n.EscalationId))).ToList();
            var continueFrom = resumeStepIndex >= plan.Steps.Count
                ? $"Every step of the plan is done. If the answer changes anything you did, change it; then finish. Do NOT redo completed steps."
                : $"Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}. Do NOT redo already-completed steps.";
            // The plan says what is finished: the checkpoint's position is the next step's, not the last finished one's (TASK-391)
            var finished = plan.Steps.Where(RunOutcomePolicy.Succeeded).Select(s => s.Index).ToList();
            var progress = finished.Count == 0 ? "" : $" and finished step(s) {string.Join(", ", finished)}";
            var message = undelivered.Count > 0
                ? HumanAnswer.Compose(undelivered) + "\n\n" +
                  "Your task was paused for a person's decision. " + continueFrom
                : unheardNotes.Count > 0 && resumeStepIndex < plan.Steps.Count
                    // A revision, not a restart (TASK-267): the note above says what changed
                    ? $"Your plan was revised (see above). Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}: " +
                      $"{plan.Steps[resumeStepIndex].Title}. Do NOT redo already-completed steps."
                    : $"You were previously working on this task{progress}. " +
                      $"The server was restarted. Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}. " +
                      "Do NOT redo already-completed steps.";
            if (unheardNotes.Count > 0)
                message = EscalationResolutionNote.Compose(unheardNotes) + "\n\n" + message;
            if (_kobold.SpecificationChangeNote(restored) is { } specificationNote)
                message = specificationNote + "\n\n" + message;
            return (message, undelivered.Count);
        }

        /// <summary>
        /// Saves what a stopped run needs to resume: the plan, and the conversation checkpoint when one is given. A
        /// parallel batch saves the conversation only when it asked, as the task has one checkpoint (TASK-171, D10).
        /// </summary>
        internal async Task SaveOnStopAsync(List<Message>? conversation)
        {
            var plan = _kobold.ImplementationPlan;
            var forPerson = _kobold.WaitsOnPerson;
            _kobold.Logger?.LogInformation(
                forPerson
                    ? "Kobold {KoboldId} stopped for a person's decision at step {StepIndex}/{TotalSteps}"
                    : "Graceful shutdown requested for Kobold {KoboldId} at step {StepIndex}/{TotalSteps}",
                ShortId, (plan?.CurrentStepIndex ?? 0) + 1, plan?.Steps.Count ?? 0);

            if (plan == null || _plans == null || string.IsNullOrEmpty(_kobold.ProjectId))
                return;

            plan.AddLogEntry(forPerson
                ? $"Stopped for a person's decision at step {plan.CurrentStepIndex + 1}"
                : $"Graceful shutdown at step {plan.CurrentStepIndex + 1}");
            await _plans.SavePlanDebouncedAsync(plan);
            if (conversation != null && (plan.BatchSteps == null || _kobold.StopAfterToolTurn))
                await _plans.SaveConversationCheckpointAsync(plan, conversation);
        }

        /// <summary>
        /// A resumed run that failed its model call before finishing a step was most likely failed BY the checkpoint (a
        /// message format the provider rejects, say): the checkpoint is deleted so the next retry starts the step fresh.
        /// True when it was.
        /// </summary>
        internal async Task<bool> DropIfItBrokeTheResumeAsync(AgentRunOutcome outcome, TaskConversationCheckpoint? checkpoint,
            int stepNow, int resumeStepIndex)
        {
            if (outcome is not (AgentRunOutcome.LlmFailed or AgentRunOutcome.NotConfigured)
                || checkpoint == null || stepNow != resumeStepIndex
                || _plans == null || string.IsNullOrEmpty(_kobold.ProjectId) || !_kobold.TaskId.HasValue)
                return false;

            _kobold.Logger?.LogWarning(
                "Deleting stale conversation checkpoint for Kobold {KoboldId} - LLM error on resume with no progress (step {StepIndex})",
                ShortId, resumeStepIndex + 1);
            await _plans.DeleteConversationCheckpointAsync(_kobold.ProjectId, _kobold.TaskId.Value.ToString());
            return true;
        }

        /// <summary>Whether a user text message of <paramref name="conversation"/> already carries <paramref name="tag"/>.</summary>
        internal static bool HoldsTag(List<Message> conversation, string tag) =>
            conversation.Any(m => m.Role == "user" && UserText(m.Content)?.Contains(tag, StringComparison.Ordinal) == true);

        private static string? UserText(object? content) => content switch
        {
            string text => text,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } json => json.GetString(),
            _ => null
        };
    }
}
