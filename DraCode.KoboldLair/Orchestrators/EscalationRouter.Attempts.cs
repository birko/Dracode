using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// One budget for every automatic attempt at a task (TASK-288, CR-12..CR-14). Each loop had its own counter or none,
    /// and some cleared each other: a fix task finishing cleared the retries and reopens, revisions and refinements were
    /// never counted, and orphan recovery reran an unfinished task with no count. Now each rerun after an incomplete run,
    /// acceptance reopen, fix round, plan revision and refinement counts on <see cref="TaskRecord.AutomaticAttempts"/>;
    /// at <c>Verification:MaxAutomaticAttempts</c> the task goes to a person on a card listing what was tried, or, with no
    /// decision store, fails with a permanent error that files no fix task. Only a person's answer clears the count.
    /// </summary>
    internal partial class EscalationRouter
    {
        private int MaxAutomaticAttempts =>
            Math.Max(1, (_drake._verification ?? new Models.Configuration.VerificationConfiguration()).MaxAutomaticAttempts);

        /// <summary>Whether another automatic attempt at the task is within its budget.</summary>
        internal bool AttemptsLeft(TaskRecord task) => task.AutomaticAttempts < MaxAutomaticAttempts;

        /// <summary>Counts one automatic attempt, and what it was.</summary>
        internal void CountAttempt(TaskRecord task, string what)
        {
            task.AutomaticAttempts++;
            task.AttemptHistory.Add($"{task.AutomaticAttempts}. {(what.Length > 300 ? what[..300] + "…" : what)}");
            if (task.AttemptHistory.Count > Drake.AttemptHistoryKept)
                task.AttemptHistory.RemoveRange(0, task.AttemptHistory.Count - Drake.AttemptHistoryKept);
        }

        /// <summary>
        /// The task used its automatic attempts and <paramref name="next"/> would be one more: it goes to a person on a
        /// card listing them, which never times out, or fails with a permanent error when no card can be raised. Nothing
        /// more is filed or rerun automatically. A task still parked on a decision being settled ("Handle it automatically",
        /// a timeout) moves to the card; one parked on an open decision already waits on a person (TASK-393).
        /// </summary>
        internal async Task GiveUpAttemptsAsync(TaskRecord task, string next)
        {
            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.Escalation,
                Question = AttemptBudgetQuestion(task, next)
            };
            if (await _drake.ParkTaskAsync(task, decision, replaceSettled: true))
            {
                _drake._logger?.LogWarning("Task {TaskId} used its {Max} automatic attempts and waits on a person",
                    task.Id[..Math.Min(8, task.Id.Length)], MaxAutomaticAttempts);
                return;
            }
            if (task.Status is TaskStatus.Done or TaskStatus.Cancelled
                || TaskLifecycle.IsParked(task.Status) && await _drake.HasOpenDecisionAsync(task.Id))
                return; // finished, or already waiting on a person, who decides
            await FailAttemptsSpentAsync(task, next);
        }

        private async Task FailAttemptsSpentAsync(TaskRecord task, string next)
        {
            _drake.TakeTaskFromItsKobolds(task);
            var previous = task.Status;
            var error = $"{ErrorClassifier.AttemptsSpentPrefix} after {task.AutomaticAttempts}; the next would have been: {next}";
            await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent, error,
                category: ErrorClassifier.ErrorCategory.Permanent);
            await _drake.SaveTasksToFileAsync();
            _drake.PublishStatusChange(task, previous, error);
            _drake._logger?.LogWarning("Task {TaskId} failed: {Error}", task.Id[..Math.Min(8, task.Id.Length)], error);
        }

        private string AttemptBudgetQuestion(TaskRecord task, string next)
        {
            var title = task.Task.Split('\n')[0];
            var lines = new List<string>
            {
                $"{Drake.AttemptBudgetMarker} the task \"{(title.Length > 160 ? title[..160] + "…" : title)}\" was tried " +
                $"{task.AutomaticAttempts} times automatically and is not tried again on its own.",
                "What was tried:"
            };
            lines.AddRange(task.AttemptHistory.Select(a => $"- {a}"));
            lines.Add($"Next would have been: {next}");
            lines.Add($"Write instructions to let it run again with them (its count starts afresh), or answer " +
                      $"\"{PendingDecisionNotification.HandleAutomatically}\" to fail it for good.");
            return string.Join("\n", lines);
        }

        /// <summary>
        /// A person's answer to a budget card: "Handle it automatically" fails the task for good (no fix task, as the card
        /// says); anything else clears the count and its retries, is recorded for the agent, and the task runs again.
        /// </summary>
        internal async Task AnswerAttemptBudgetAsync(TaskRecord task, string answer)
        {
            if (!TaskLifecycle.IsParked(task.Status))
                return;
            if (answer == PendingDecisionNotification.HandleAutomatically)
            {
                await FailAttemptsSpentAsync(task, "a person chose to stop it");
                return;
            }
            task.AutomaticAttempts = 0;
            task.RetryCount = 0;
            task.AcceptanceAttempts = 0;
            task.NextRetryAt = null;
            task.LastRetryAttempt = null;
            _drake._taskTracker.ClearError(task);
            await _drake.UnparkAsync(task);
        }
    }
}
