using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// An escalating run waits for its answer (TASK-269): an escalation on a task with a run holds the task, the run
    /// stops at its next turn boundary (as for a question), and the escalation is settled on the saved plan before the
    /// task runs again. A run that went on meanwhile made the planner's revision stale (TASK-267 dropped it) and built on
    /// the approach it had called wrong.
    /// </summary>
    public partial class Drake
    {
        /// <summary>Held tasks, each with the escalation it waits on.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _held = new();

        /// <summary>How long a held task's run may take to reach its turn boundary before it is cancelled.</summary>
        internal TimeSpan RunStopWait { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>True while the task waits for an escalation on it to be settled.</summary>
        internal bool IsHeld(string taskId) => _held.ContainsKey(taskId);

        /// <summary>
        /// Holds the task for <paramref name="alert"/> when it has a run: from now its Kobold stops at its next turn
        /// boundary. Returns whether this escalation holds it; one that finds the task held by another is not.
        /// </summary>
        internal bool HoldForEscalation(EscalationAlert alert)
        {
            if (string.IsNullOrEmpty(alert.TaskId) || !_runCancellations.ContainsKey(alert.TaskId))
                return _held.TryGetValue(alert.TaskId ?? "", out var holder) && holder == alert.Id;
            return _held.GetOrAdd(alert.TaskId, alert.Id) == alert.Id;
        }

        /// <summary>Waits for the held task's run to end; cancels it after <see cref="RunStopWait"/>.</summary>
        private async Task WaitForRunToStopAsync(string taskId)
        {
            var deadline = DateTime.UtcNow + RunStopWait;
            while (_runCancellations.ContainsKey(taskId))
            {
                if (DateTime.UtcNow >= deadline)
                {
                    _logger?.LogWarning("Task {TaskId}'s run did not stop for its escalation within {Wait}; cancelling it",
                        taskId[..Math.Min(8, taskId.Length)], RunStopWait);
                    CancelRun(taskId);
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }
        }

        /// <summary>
        /// Ends the hold: a task the escalation left neither parked nor finished goes back to Unassigned, and its next run
        /// resumes on its plan as the escalation left it.
        /// </summary>
        private async Task ReleaseHoldAsync(EscalationAlert alert)
        {
            if (string.IsNullOrEmpty(alert.TaskId)
                || !_held.TryRemove(new KeyValuePair<string, string>(alert.TaskId, alert.Id)))
                return;
            var task = _taskTracker.GetTaskById(alert.TaskId);
            if (task == null || task.Status is TaskStatus.Unassigned or TaskStatus.Done or TaskStatus.Failed or TaskStatus.Cancelled
                || TaskLifecycle.IsParked(task.Status) || _runCancellations.ContainsKey(task.Id))
                return;
            var previous = task.Status;
            await UpdateTaskWithWalAsync(task, TaskStatus.Unassigned, task.AssignedAgent);
            await SaveTasksToFileAsync();
            PublishStatusChange(task, previous, $"Escalation settled: {alert.Resolution}");
        }

        /// <summary>
        /// The automatic answer failed (no revised plan, an unusable refinement, an error): the task goes to a person on
        /// the escalation card, which says why (TASK-269). False when it could not be parked (no decision store).
        /// </summary>
        private async Task<bool> AskPersonAfterFailureAsync(EscalationAlert alert, string why)
        {
            alert.Summary = $"{alert.Summary} (The automatic answer failed: {why}.)";
            return await TryRouteToHumanAsync(alert, EscalationDisposition.HumanDecisionRequired);
        }
    }
}
