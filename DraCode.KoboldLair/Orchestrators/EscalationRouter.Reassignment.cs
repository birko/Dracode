using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// Hands a task to another agent type when its agent escalated that it was the wrong type (TASK-258, FEATURE-032 D4).
    /// The new type is the Kobold's own suggestion, else Wyvern's choice, else <c>coding</c>, never one the task already
    /// ran as. The new agent starts on a fresh plan, briefed on the earlier attempt (TASK-026's note). After
    /// <see cref="MaxReassignments"/> the next such escalation goes to a person, who may answer with an agent type.
    /// </summary>
    internal partial class EscalationRouter
    {
        private const string FallbackAgentType = "coding";

        /// <summary>
        /// The automatic route of a WrongAgentType escalation. Null when it went to a person, whose decision now holds the
        /// task; otherwise the resolution.
        /// </summary>
        private async Task<string?> ReassignEscalatedTaskAsync(EscalationAlert alert, EscalationDisposition? disposition)
        {
            if (string.IsNullOrEmpty(alert.TaskId) || _drake._taskTracker.GetTaskById(alert.TaskId) is not { } task)
                return $"Task {alert.TaskId} not found";
            // A parked task is reassigned only by its own decision's automatic route, which passes a disposition
            if (task.Status is TaskStatus.Done or TaskStatus.Cancelled || (TaskLifecycle.IsParked(task.Status) && disposition == null))
                return $"Reassignment: no change — the task became {TaskLifecycle.State(task.Status)} meanwhile";

            var current = AgentTypeValidator.Normalize(task.AssignedAgent ?? alert.AgentType);
            var tried = task.TriedAgentTypes.Append(current).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // A person's "Handle it automatically" or a timeout passes its disposition: it is not sent back to them
            if (task.TriedAgentTypes.Count >= Drake.MaxReassignments && disposition == null)
            {
                alert.Summary += $" (it has run as {string.Join(", ", tried)}; answer with the agent type to run it as, or let " +
                                 "it be handled automatically)";
                if (await TryRouteToHumanAsync(alert, EscalationDisposition.HumanDecisionRequired))
                    return null;
                return await FailUnassignableAsync(task, alert, tried);
            }

            var choice = await ChooseAgentTypeAsync(task, alert, tried);
            if (choice is not { } next)
                return await FailUnassignableAsync(task, alert, tried);
            await ReassignToAsync(task, alert, next.AgentType, next.Why);
            return $"Reassigned from {current} to {next.AgentType} ({next.Why})";
        }

        private async Task<(string AgentType, string Why)?> ChooseAgentTypeAsync(TaskRecord task, EscalationAlert alert,
            IReadOnlyCollection<string> tried)
        {
            bool Untried(string type) => !tried.Contains(type, StringComparer.OrdinalIgnoreCase);

            if (AgentTypeValidator.IsValid(alert.SuggestedAgentType) // Birko: EscalationAlert.SuggestedAgentType
                && AgentTypeValidator.Normalize(alert.SuggestedAgentType) is var suggested && Untried(suggested))
                return (suggested, "suggested by the agent that escalated");

            var blocker = ReflectionBlockers.Latest(alert.ReflectionHistory) ?? alert.Summary;
            if (_drake._wyvern != null && await _drake._wyvern.ChooseAgentTypeAsync(task.Task, blocker, tried) is { } chosen && Untried(chosen.AgentType))
                return (chosen.AgentType, $"chosen by Wyvern: {chosen.Reason}");

            return Untried(FallbackAgentType) ? (FallbackAgentType, "the general coding agent, as nothing better was named") : null;
        }

        /// <summary>
        /// Gives <paramref name="task"/> to <paramref name="nextType"/>: its runs stopped, the type it ran as recorded as
        /// tried, a fresh plan with the briefing, and the old conversation dropped.
        /// </summary>
        private async Task ReassignToAsync(TaskRecord task, EscalationAlert alert, string nextType, string why)
        {
            var plan = (Guid.TryParse(alert.WorkerId, out var workerId) ? _drake._koboldFactory.GetKobold(workerId)?.ImplementationPlan : null)
                       ?? (_drake._planService != null && !string.IsNullOrEmpty(_drake._projectId) ? await _drake._planService.LoadPlanAsync(_drake._projectId, task.Id) : null);

            var previousType = AgentTypeValidator.Normalize(task.AssignedAgent ?? alert.AgentType);
            var previous = task.Status;
            _drake.TakeTaskFromItsKobolds(task);
            if (!task.TriedAgentTypes.Contains(previousType, StringComparer.OrdinalIgnoreCase))
                task.TriedAgentTypes.Add(previousType);
            _drake._taskTracker.ClearError(task);
            await _drake.ResetSpendCountAsync(task); // another agent type starts afresh (TASK-027)
            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, nextType);
            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, previous, $"Reassigned from {previousType} to {nextType}");
            _drake._logger?.LogInformation("Task {TaskId} reassigned from {From} to {To}: {Why}",
                task.Id[..Math.Min(8, task.Id.Length)], previousType, nextType, why);

            if (_drake._planService == null || string.IsNullOrEmpty(_drake._projectId))
                return;
            var note = _drake.ResolutionFeedback ? EscalationResolutionNote.ForReassignment(alert, previousType, nextType, why, plan) : null;
            plan ??= new KoboldImplementationPlan { ProjectId = _drake._projectId, TaskId = task.Id, TaskDescription = task.Task };
            plan.Status = PlanStatus.Failed;
            plan.ErrorMessage = $"Replaced: the task was reassigned to {nextType}";
            if (note != null)
                plan.ResolutionNotes.Add(note);
            await _drake._planService.SavePlanAsync(plan);
            await _drake._planService.DeleteConversationCheckpointAsync(_drake._projectId, task.Id);
        }

        /// <summary>No agent type is left to try: the task fails, with a fix task where the project files them.</summary>
        private async Task<string> FailUnassignableAsync(TaskRecord task, EscalationAlert alert, IReadOnlyCollection<string> tried)
        {
            var previous = task.Status;
            var error = $"No agent type could take this task: it ran as {string.Join(", ", tried)}, and each escalated that it " +
                        $"was the wrong type ({alert.Summary})";
            _drake.TakeTaskFromItsKobolds(task);
            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent, error);
            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, previous, error);
            await _drake.FileFixTaskAsync(task, "reassignment", $"no agent type could take it (tried {string.Join(", ", tried)})");
            return $"Failed: {error}";
        }

        /// <summary>
        /// A person answered a wrong-type escalation with an agent type: the task runs as that type (TASK-258).
        /// </summary>
        internal async Task ApplyChosenAgentTypeAsync(TaskRecord task, PendingDecision decision, string answer)
        {
            if (decision.Escalation is not { Type: EscalationType.WrongAgentType } alert || !AgentTypeValidator.IsValid(answer.Trim()))
                return;
            await ReassignToAsync(task, alert, AgentTypeValidator.Normalize(answer.Trim()), "chosen by a person");
        }
    }
}
