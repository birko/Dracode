using Birko.BackgroundJobs;
using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using static DraCode.KoboldLair.Server.Helpers.LogFormatHelper;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Server.Jobs
{
    /// <summary>
    /// Background job that automatically retries failed tasks with transient errors.
    /// Uses exponential backoff and circuit breaker pattern to handle provider outages.
    /// Replaces the legacy FailureRecoveryService hosted service.
    /// </summary>
    public class FailureRecoveryJob : IJob
    {
        private readonly ILogger<FailureRecoveryJob> _logger;
        private readonly IProjectRepository _projectRepository;
        private readonly ProjectService _projectService;
        private readonly ProviderCircuitBreaker _circuitBreaker;
        private readonly DrakeFactory _drakeFactory;
        private readonly int _maxRetryAttempts;
        private readonly TimeSpan[] _retryBackoffSchedule;

        public FailureRecoveryJob(
            ILogger<FailureRecoveryJob> logger,
            IProjectRepository projectRepository,
            ProjectService projectService,
            ProviderCircuitBreaker circuitBreaker,
            DrakeFactory drakeFactory,
            int maxRetryAttempts = 5)
        {
            _logger = logger;
            _projectRepository = projectRepository;
            _projectService = projectService;
            _circuitBreaker = circuitBreaker;
            _drakeFactory = drakeFactory;
            _maxRetryAttempts = maxRetryAttempts;

            // Exponential backoff schedule: 1min, 2min, 5min, 15min, 30min
            _retryBackoffSchedule =
            [
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(2),
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(15),
                TimeSpan.FromMinutes(30)
            ];
        }

        /// <summary>
        /// Executes the failure recovery cycle: scans all in-progress projects for failed tasks
        /// and retries eligible ones based on error classification, retry count, and backoff timing.
        /// </summary>
        public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            var projects = _projectService.GetAllProjects()
                .Where(p => p.Status == ProjectStatus.InProgress
                            && p.ExecutionState == ProjectExecutionState.Running)
                .ToList();

            if (projects.Count == 0)
            {
                _logger.LogDebug("No in-progress projects to check for failed tasks");
                return;
            }

            _logger.LogDebug("Checking {ProjectCount} projects for failed tasks", projects.Count);

            var totalRetried = 0;
            var totalSkipped = 0;

            foreach (var project in projects)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var result = await ProcessProjectFailedTasksAsync(project, cancellationToken);
                    totalRetried += result.retried;
                    totalSkipped += result.skipped;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing failed tasks for project {ProjectId}", project.Id);
                }
            }

            if (totalRetried > 0 || totalSkipped > 0)
            {
                _logger.LogInformation(
                    "Recovery cycle complete: {Retried} tasks retried, {Skipped} tasks skipped",
                    totalRetried,
                    totalSkipped);
            }
        }

        /// <summary>
        /// Processes failed tasks for a specific project.
        /// </summary>
        private async Task<(int retried, int skipped)> ProcessProjectFailedTasksAsync(
            Project project,
            CancellationToken cancellationToken)
        {
            // Get all Drakes for this project
            var drakes = _drakeFactory.GetDrakesByProject(project.Id);
            if (drakes.Count == 0)
            {
                return (0, 0);
            }

            var retriedCount = 0;
            var skippedCount = 0;

            foreach (var drake in drakes)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var failedTasks = drake.GetAllTasks()
                    .Where(t => t.Status == TaskStatus.Failed)
                    .ToList();

                foreach (var task in failedTasks)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var shouldRetry = ShouldRetryTask(task);

                    if (shouldRetry)
                    {
                        await RetryTaskAsync(drake, task);
                        retriedCount++;
                    }
                    else
                    {
                        skippedCount++;
                        // Recovery gave up on it: the failure becomes a tracked fix task (TASK-223), once
                        if (GaveUpReason(task, _maxRetryAttempts) is { } reason)
                            await drake.FileFixTaskAsync(task, "failure", reason);
                    }
                }
            }

            return (retriedCount, skippedCount);
        }

        /// <summary>
        /// Why recovery will never retry this failed task, or null when it may yet (TASK-223, FEATURE-078 D14): a permanent
        /// error, or its retries used up. An acceptance failure files its own fix task (TASK-025), and a fix task that fails
        /// gets none, so fixes do not stack.
        /// </summary>
        public static string? GaveUpReason(TaskRecord task, int maxRetryAttempts)
        {
            if (string.IsNullOrWhiteSpace(task.ErrorMessage) || task.FixesTaskId != null)
                return null;
            if (task.ErrorMessage.StartsWith(ErrorClassifier.AcceptanceFailurePrefix, StringComparison.OrdinalIgnoreCase))
                return null;
            // A task that used its automatic attempts (TASK-288) gets nothing more filed
            if (task.ErrorMessage.StartsWith(ErrorClassifier.AttemptsSpentPrefix, StringComparison.OrdinalIgnoreCase))
                return null;
            if (IsPermanent(task))
                return $"it failed with an error that is not retried: {Truncate(task.ErrorMessage, 300)}";
            if (task.RetryCount >= maxRetryAttempts)
                return $"it failed {task.RetryCount + 1} times; the last error: {Truncate(task.ErrorMessage, 300)}";
            return null;
        }

        /// <summary>
        /// Whether the task's failure is not retried (TASK-129): its stored category, set from the provider's
        /// classification or the text when it failed; a task stored before TASK-129 without one is read from its text.
        /// </summary>
        public static bool IsPermanent(TaskRecord task) => task.ErrorCategory switch
        {
            "Permanent" => true,
            "Transient" => false,
            _ => ErrorClassifier.IsPermanent(task.ErrorMessage),
        };

        /// <summary>
        /// Determines if a task should be retried based on error category, retry count, and timing.
        /// </summary>
        private bool ShouldRetryTask(TaskRecord task)
        {
            var now = DateTime.UtcNow;

            // Skip if no error message
            if (string.IsNullOrWhiteSpace(task.ErrorMessage))
            {
                _logger.LogDebug(
                    "Skipping task {TaskId}: No error message",
                    ShortId(task.Id));
                return false;
            }

            // Check if error is transient
            if (IsPermanent(task))
            {
                _logger.LogDebug(
                    "Skipping task {TaskId}: Permanent error - {Error}",
                    ShortId(task.Id),
                    Truncate(task.ErrorMessage, 100));
                return false;
            }

            // Check retry count
            if (task.RetryCount >= _maxRetryAttempts)
            {
                _logger.LogDebug(
                    "Skipping task {TaskId}: Max retries ({MaxRetries}) exceeded",
                    ShortId(task.Id),
                    _maxRetryAttempts);
                return false;
            }

            // Check if it's time to retry (based on exponential backoff)
            if (task.NextRetryAt.HasValue && now < task.NextRetryAt.Value)
            {
                var waitTime = task.NextRetryAt.Value - now;
                _logger.LogDebug(
                    "Skipping task {TaskId}: Next retry in {Minutes:F1} minutes",
                    ShortId(task.Id),
                    waitTime.TotalMinutes);
                return false;
            }

            // Check circuit breaker
            if (!string.IsNullOrWhiteSpace(task.Provider) && !_circuitBreaker.CanRetry(task.Provider))
            {
                _logger.LogDebug(
                    "Skipping task {TaskId}: Circuit breaker open for provider {Provider}",
                    ShortId(task.Id),
                    task.Provider);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Retries a failed task by resetting it to Unassigned status.
        /// </summary>
        private async Task RetryTaskAsync(Drake drake, TaskRecord task)
        {
            var taskPreview = Truncate(task.Task);

            _logger.LogInformation(
                "Retrying task {TaskId} (attempt {Attempt}/{Max})\n" +
                "  Provider: {Provider}\n" +
                "  Task: {Task}\n" +
                "  Last error: {Error}",
                ShortId(task.Id),
                task.RetryCount + 1,
                _maxRetryAttempts,
                task.Provider ?? "unknown",
                taskPreview,
                Truncate(task.ErrorMessage ?? "unknown", 100));

            // Update retry metadata
            task.RetryCount++;
            task.LastRetryAttempt = DateTime.UtcNow;

            // Calculate next retry time using exponential backoff
            var backoffIndex = Math.Min(task.RetryCount, _retryBackoffSchedule.Length) - 1;
            task.NextRetryAt = DateTime.UtcNow + _retryBackoffSchedule[backoffIndex];

            // Reset task to Unassigned so Drake will pick it up again
            drake.UpdateTask(task, TaskStatus.Unassigned);

            // Clear error message so it doesn't show as errored while retrying
            task.ErrorMessage = $"Retry {task.RetryCount}/{_maxRetryAttempts} - Previous error: {task.ErrorMessage}";

            // Clear escalation alerts from the associated plan (if any) to prevent stale escalation history
            await drake.ClearEscalationsForTaskAsync(task.Id);

            // Force save task state
            await drake.SaveTasksToFileAsync();
        }
    }
}
