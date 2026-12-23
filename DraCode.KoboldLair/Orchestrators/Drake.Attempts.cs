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
    public partial class Drake
    {
        /// <summary>How many of a task's attempts its history keeps, newest last.</summary>
        public const int AttemptHistoryKept = 20;

        /// <summary>The budget card's question opens with this (an escalation card with no escalation behind it).</summary>
        public const string AttemptBudgetMarker = "Automatic attempts used up:";

        private int MaxAutomaticAttempts =>
            Math.Max(1, (_verification ?? new Models.Configuration.VerificationConfiguration()).MaxAutomaticAttempts);

        /// <summary>Whether another automatic attempt at the task is within its budget.</summary>
        internal bool AttemptsLeft(TaskRecord task) => task.AutomaticAttempts < MaxAutomaticAttempts;

        /// <summary>Counts one automatic attempt, and what it was.</summary>
        internal void CountAttempt(TaskRecord task, string what)
        {
            task.AutomaticAttempts++;
            task.AttemptHistory.Add($"{task.AutomaticAttempts}. {(what.Length > 300 ? what[..300] + "…" : what)}");
            if (task.AttemptHistory.Count > AttemptHistoryKept)
                task.AttemptHistory.RemoveRange(0, task.AttemptHistory.Count - AttemptHistoryKept);
        }

        /// <summary>Whether <paramref name="decision"/> is a budget card (<see cref="GiveUpAttemptsAsync"/>).</summary>
        public static bool IsAttemptBudgetCard(PendingDecision decision) =>
            decision.Source == PendingDecisionSource.Escalation && decision.Escalation == null
            && decision.Question.StartsWith(AttemptBudgetMarker, StringComparison.Ordinal);

        /// <summary>
        /// The task used its automatic attempts and <paramref name="next"/> would be one more: it goes to a person on a
        /// card listing them, which never times out, or fails with a permanent error when no card can be raised. Nothing
        /// more is filed or rerun automatically.
        /// </summary>
        internal async Task GiveUpAttemptsAsync(TaskRecord task, string next)
        {
            var decision = new PendingDecision
            {
                Disposition = EscalationDisposition.HumanDecisionRequired,
                Source = PendingDecisionSource.Escalation,
                Question = AttemptBudgetQuestion(task, next)
            };
            if (!TaskLifecycle.IsParked(task.Status) && await ParkTaskAsync(task, decision))
            {
                _logger?.LogWarning("Task {TaskId} used its {Max} automatic attempts and waits on a person",
                    task.Id[..Math.Min(8, task.Id.Length)], MaxAutomaticAttempts);
                return;
            }
            if (TaskLifecycle.IsParked(task.Status))
                return; // already waiting on a person, who decides
            await FailAttemptsSpentAsync(task, next);
        }

        private async Task FailAttemptsSpentAsync(TaskRecord task, string next)
        {
            TakeTaskFromItsKobolds(task);
            var previous = task.Status;
            var error = $"{ErrorClassifier.AttemptsSpentPrefix} after {task.AutomaticAttempts}; the next would have been: {next}";
            await UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent, error,
                category: ErrorClassifier.ErrorCategory.Permanent);
            await SaveTasksToFileAsync();
            PublishStatusChange(task, previous, error);
            _logger?.LogWarning("Task {TaskId} failed: {Error}", task.Id[..Math.Min(8, task.Id.Length)], error);
        }

        private string AttemptBudgetQuestion(TaskRecord task, string next)
        {
            var title = task.Task.Split('\n')[0];
            var lines = new List<string>
            {
                $"{AttemptBudgetMarker} the task \"{(title.Length > 160 ? title[..160] + "…" : title)}\" was tried " +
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
            _taskTracker.ClearError(task);
            await UnparkAsync(task);
        }
    }
}
