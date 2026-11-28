namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>
    /// A task's state in the lifecycle vocabulary (TASK-210, FEATURE-078 D1): to do · in progress · verify · done ·
    /// cancelled, with failed kept beside them, and blocked a flag with its reason rather than a state. The stored
    /// <see cref="TaskStatus"/> keeps its numbers; this is how every view (the web UI, Dragon, the task files) names it.
    /// </summary>
    public static class TaskLifecycle
    {
        public const string ToDo = "to do";
        public const string InProgress = "in progress";
        public const string VerifyState = "verify";
        public const string DoneState = "done";
        public const string FailedState = "failed";
        public const string CancelledState = "cancelled";

        /// <summary>The lifecycle state a stored status reads as.</summary>
        public static string State(TaskStatus status) => status switch
        {
            TaskStatus.Unassigned or TaskStatus.BlockedByFailure => ToDo,
            TaskStatus.NotInitialized or TaskStatus.Working or TaskStatus.AwaitingHumanDecision => InProgress,
            TaskStatus.Verify => VerifyState,
            TaskStatus.Done => DoneState,
            TaskStatus.Failed => FailedState,
            TaskStatus.Cancelled => CancelledState,
            _ => status.ToString().ToLowerInvariant()
        };

        /// <summary>
        /// Why the task is blocked, or null: a failed dependency, a question waiting on the person, or (given the other
        /// tasks, <paramref name="all"/>) a dependency that was cancelled. A finished or cancelled task waits on nothing.
        /// </summary>
        public static string? BlockedReason(TaskRecord task, IEnumerable<TaskRecord>? all = null)
        {
            switch (task.Status)
            {
                case TaskStatus.BlockedByFailure: return "blocked by a failed task";
                case TaskStatus.AwaitingHumanDecision: return "waiting on your answer";
                case TaskStatus.Done or TaskStatus.Cancelled or TaskStatus.Failed or TaskStatus.Verify: return null;
            }
            if (all == null || task.Dependencies.Count == 0)
                return null;
            var cancelled = all.Where(t => t.Status == TaskStatus.Cancelled && TaskTags.Of(t.Task) is { } tag &&
                    task.Dependencies.Contains(tag, StringComparer.OrdinalIgnoreCase))
                .Select(t => TaskTags.Of(t.Task)!).ToList();
            return cancelled.Count == 0 ? null : $"waits on cancelled task {string.Join(", ", cancelled)}";
        }

        /// <summary>Whether the task waits on a person's decision: a question or escalation, or a review (verify).</summary>
        public static bool IsParked(TaskStatus status) => status is TaskStatus.AwaitingHumanDecision or TaskStatus.Verify;

        /// <summary>The status a task parks in for a decision: a review or approval is verify, anything else waits on an answer.</summary>
        public static TaskStatus ParkedStatus(PendingDecisionSource source) =>
            source == PendingDecisionSource.Approval ? TaskStatus.Verify : TaskStatus.AwaitingHumanDecision;
    }

    /// <summary>What cancelling a task did (TASK-210).</summary>
    public enum TaskCancelOutcome
    {
        /// <summary>The task is cancelled now.</summary>
        Cancelled,

        /// <summary>No task has that id here.</summary>
        NotFound,

        /// <summary>The task is done, already cancelled, or waits on a person's decision (answer it instead).</summary>
        NotCancellable
    }

    /// <summary>The outcome of a cancel, with the task's status when it was not cancelled.</summary>
    public sealed record TaskCancel(TaskCancelOutcome Outcome, TaskStatus? Status);
}
