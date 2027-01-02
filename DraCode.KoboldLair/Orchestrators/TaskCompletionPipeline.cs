using Birko.VersionControl.Git;
using Birko.AI.Orchestration.Models;
using System.Threading.Channels;
using Birko.AI.Models;
using Birko.EventBus;
using Birko.AI;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Events;
using DraCode.KoboldLair.Factories;
using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// What happens when a Kobold's run ends (TASK-310 seam 1, CR-42): its status reaches the task one sync at a time
    /// (TASK-292); a Done passes Wyrm's Critical verification steps (TASK-285) and the acceptance check (TASK-025) before it
    /// is logged; then the events, the circuit breaker, the checkpoint clean-up, the handoff note (TASK-274), the commit
    /// (its landed SHA logged, TASK-286) and the save. Orphan recovery finishes a task through the same steps
    /// (TASK-286). Moved out of <see cref="Drake"/>, which delegates to it; it reads the Drake's state through it.
    /// </summary>
    internal sealed class TaskCompletionPipeline
    {
        private readonly Drake _drake;

        // One completion sync at a time per task (TASK-292)
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _completionGates = new();

        internal TaskCompletionPipeline(Drake drake) => _drake = drake;

        /// <summary>
        /// Syncs task status from Kobold's current state (async version).
        /// Drake observes Kobold state but does not forcefully change it.
        /// Also commits changes to git when a task completes successfully.
        /// </summary>
        /// <param name="kobold">Kobold to sync from</param>
        internal async Task SyncTaskFromKoboldAsync(Kobold kobold, string? worktreePath = null)
        {
            if (!kobold.TaskId.HasValue)
                return;

            // One sync at a time per task (TASK-292, CR-22): the monitor and the executor's final sync could both enter
            // the Done path for one Kobold, running the acceptance check twice or committing in the wrong folder
            var gate = _completionGates.GetOrAdd(kobold.TaskId.Value.ToString(), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                await SyncTaskFromKoboldCoreAsync(kobold, worktreePath);
            }
            finally
            {
                _drake._committingTasks.TryRemove(kobold.TaskId.Value.ToString(), out _);
                gate.Release();
            }
        }

        /// <summary>
        /// Whether the task was taken from its finished run: cancelled, or refined or given to another agent type. Its checks
        /// take minutes, so this is asked again after them; the run's end then writes nothing over it (TASK-394).
        /// </summary>
        internal bool WasTaken(TaskRecord task, Kobold? kobold) =>
            task.Status == TaskStatus.Cancelled || kobold != null && _drake._settledKobolds.ContainsKey(kobold.Id);

        /// <summary>Runs the write that ends the run unless the task was taken; a cancel cannot come between the two.</summary>
        internal Task<bool> UnlessTakenAsync(TaskRecord task, Kobold? kobold, Func<Task> write) =>
            _drake._parking.WhileNotParkingAsync(async () =>
            {
                if (WasTaken(task, kobold))
                {
                    _drake._logger?.LogInformation("Task {TaskId} was taken from its run while it was checked; left {Status}",
                        task.Id[..Math.Min(8, task.Id.Length)], task.Status);
                    return false;
                }
                await write();
                return true;
            });

        internal async Task SyncTaskFromKoboldCoreAsync(Kobold kobold, string? worktreePath)
        {
            var task = _drake._taskTracker.GetTaskById(kobold.TaskId!.Value.ToString());
            if (task == null)
                return;

            // A parked task leaves its state only through its pending decision, never from a Kobold's status
            if (TaskLifecycle.IsParked(task.Status))
                return;

            // Drake took the task from this Kobold (a refinement or a cancel): its run's end writes nothing (TASK-257)
            if (WasTaken(task, kobold))
                return;

            // Store previous status to detect transitions
            var previousStatus = task.Status;

            // Map Kobold status to Task status
            var taskStatus = kobold.Status switch
            {
                KoboldStatus.Unassigned => TaskStatus.Unassigned,
                KoboldStatus.Assigned => TaskStatus.NotInitialized,
                KoboldStatus.Working => TaskStatus.Working,
                KoboldStatus.Done => TaskStatus.Done,
                KoboldStatus.Failed => TaskStatus.Failed,
                _ => task.Status // Keep current if unknown
            };

            // Already synced to this Kobold's end: a second sync would repeat its WAL entry, events and breaker count
            if (previousStatus == taskStatus && taskStatus is TaskStatus.Done or TaskStatus.Failed)
                return;

            // Wyrm's Critical verification steps, then the acceptance check, decide before Done reaches the WAL, the event
            // bus or the circuit breaker (TASK-285, TASK-025): a failed step reopens the task like an unmet promise
            if (previousStatus != TaskStatus.Done && taskStatus == TaskStatus.Done && kobold.IsSuccess
                && !await PassesPostTaskVerificationAsync(task, kobold, worktreePath))
                return;

            if (_drake.Acceptance != null && previousStatus != TaskStatus.Done && taskStatus == TaskStatus.Done && kobold.IsSuccess
                && !await _drake._gate.PassesAcceptanceAsync(task, kobold, worktreePath))
                return;

            // Its feature does not count it as done before its commit is made (TASK-351)
            if (previousStatus != TaskStatus.Done && taskStatus == TaskStatus.Done && kobold.IsSuccess)
                _drake._committingTasks[task.Id] = 0;

            // Update task with WAL logging for crash safety
            if (!await UnlessTakenAsync(task, kobold, () => _drake.UpdateTaskWithWalAsync(task, taskStatus, task.AssignedAgent,
                    kobold.HasError ? (kobold.ErrorMessage ?? "Unknown error") : null, kobold.HasError ? kobold.Failure : null)))
                return;

            // Unregister agent from shared planning context when done or failed
            if ((taskStatus == TaskStatus.Done || taskStatus == TaskStatus.Failed) &&
                !string.IsNullOrEmpty(_drake._projectId) && _drake._sharedPlanningContext != null)
            {
                _ = _drake._sharedPlanningContext.UnregisterAgentAsync(
                    kobold.Id.ToString(),
                    taskStatus == TaskStatus.Done,
                    kobold.ErrorMessage);
            }

            // Publish Kobold lifecycle terminal event (Completed/Failed/TimedOut)
            if ((taskStatus == TaskStatus.Done || taskStatus == TaskStatus.Failed) && _drake._eventBus != null)
            {
                var action = taskStatus == TaskStatus.Done
                    ? KoboldLifecycleAction.Completed
                    : (kobold.ErrorMessage?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true
                        ? KoboldLifecycleAction.TimedOut
                        : KoboldLifecycleAction.Failed);

                try
                {
                    _ = _drake._eventBus.PublishAsync(new KoboldLifecycleEvent
                    {
                        ProjectId = _drake._projectId ?? "unknown",
                        TaskId = task.Id,
                        AgentType = task.AssignedAgent ?? "unknown",
                        KoboldId = kobold.Id,
                        Action = action
                    });
                }
                catch (Exception ex)
                {
                    _drake._logger?.LogDebug(ex, "Failed to publish KoboldLifecycleEvent.{Action} for kobold {KoboldId}", action, kobold.Id);
                }
            }

            // Clean up conversation checkpoint when task reaches terminal state
            if ((taskStatus == TaskStatus.Done || taskStatus == TaskStatus.Failed) && 
                !string.IsNullOrEmpty(_drake._projectId) && _drake._planService != null)
            {
                _ = _drake._planService.DeleteConversationCheckpointAsync(_drake._projectId, task.Id);
                _drake._logger?.LogDebug(
                    "Cleaned up conversation checkpoint for completed task {TaskId} (status: {Status})",
                    task.Id[..Math.Min(8, task.Id.Length)], taskStatus);
            }

            // Report failure to circuit breaker
            if (taskStatus == TaskStatus.Failed && !string.IsNullOrWhiteSpace(task.Provider))
            {
                _drake._circuitBreaker?.RecordFailure(task.Provider);
                _drake._logger?.LogDebug(
                    "Reported failure to circuit breaker for provider {Provider} (task {TaskId})",
                    task.Provider, task.Id[..Math.Min(8, task.Id.Length)]);
            }
            // Report success to circuit breaker to reset failure counter
            else if (taskStatus == TaskStatus.Done && !string.IsNullOrWhiteSpace(task.Provider))
            {
                _drake._circuitBreaker?.RecordSuccess(task.Provider);
            }

            // Log status transition if changed and publish event
            if (previousStatus != taskStatus)
            {
                var projectInfo = _drake._projectId ?? "unknown project";
                var taskPreview = task.Task.Length > 60 ? task.Task.Substring(0, 60) + "..." : task.Task;
                _drake._logger?.LogInformation(
                    "Task status updated: {OldStatus} → {NewStatus}\n" +
                    "  Project: {ProjectId}\n" +
                    "  Task ID: {TaskId}\n" +
                    "  Task: {TaskDescription}",
                    previousStatus, taskStatus, projectInfo, task.Id[..Math.Min(8, task.Id.Length)], taskPreview);

                // Publish task status changed event
                if (_drake._eventBus != null)
                {
                    try
                    {
                        _ = _drake._eventBus.PublishAsync(new TaskStatusChangedEvent
                        {
                            ProjectId = _drake._projectId ?? "unknown",
                            TaskId = task.Id,
                            OldStatus = previousStatus.ToString(),
                            NewStatus = taskStatus.ToString(),
                            ErrorMessage = kobold.HasError ? kobold.ErrorMessage : null
                        });
                    }
                    catch (Exception ex)
                    {
                        _drake._logger?.LogDebug(ex, "Failed to publish TaskStatusChangedEvent for task {TaskId}", task.Id[..Math.Min(8, task.Id.Length)]);
                    }
                }
            }

            // Bug A fix — run side-effects (verification + commit) BEFORE persisting Done to disk.
            // The WAL entry from _drake.UpdateTaskWithWalAsync above gives us crash-recovery semantics if we
            // crash between here and the final save; the WAL replay path can re-run the verify+commit.
            // If we saved Done to disk before commit ran, a mid-flow crash would leave a permanent Done
            // status with no commit in git history and no recovery trigger.
            if (previousStatus != TaskStatus.Done && taskStatus == TaskStatus.Done && kobold.IsSuccess)
            {
                // Written while the task's changes are still uncommitted, so the diff it reads is the task's (TASK-274)
                await WriteHandoffNoteAsync(task, kobold);

                // CommitTaskCompletionAsync may demote task.Status to Failed on commit failure (Option 1).
                await CommitTaskCompletionAsync(kobold, task, worktreePath);
            }

            // Persist final state. Read task.Status (not the local taskStatus) since side-effects above
            // may have demoted Done -> Failed; its feature counts the task from this save on (TASK-351).
            // Immediate save for terminal states prevents race with
            // ReloadTasksFromFileAsync; debounced save is fine for in-flight transitions.
            _drake._committingTasks.TryRemove(task.Id, out _);
            if (task.Status == TaskStatus.Done || task.Status == TaskStatus.Failed)
            {
                await _drake.SaveTasksToFileAsync();
            }
            else
            {
                _drake.SaveTasksToFile();
            }
        }

        /// <summary>
        /// Runs Wyrm's Critical verification steps on a finished task (TASK-285): true lets Done through. A failed step
        /// reopens the task with the step's output as its finding, through the acceptance check's route and attempt count
        /// (escalated or failed past <c>MaxAcceptanceReopens</c>), whether or not the acceptance check is on.
        /// </summary>
        internal async Task<bool> PassesPostTaskVerificationAsync(TaskRecord task, Kobold? kobold, string? worktreePath)
        {
            var failures = await PostTaskVerificationFailuresAsync(kobold, task, worktreePath);
            if (failures.Count == 0)
                return true;
            if (WasTaken(task, kobold))
                return false;

            _drake._logger?.LogWarning("Post-task verification failed for task {TaskId}: {Failures}",
                task.Id[..Math.Min(8, task.Id.Length)], string.Join(" ", failures));
            if (!await _drake._gate.LeaveNoteForApprovalAsync(task, kobold, worktreePath, unmet: true))
                return false;
            ReleaseFinishedKobold(task, kobold, "post-task verification failed");
            await _drake._gate.ReopenOrEscalateAsync(task, failures, kobold, worktreePath);
            return false;
        }

        /// <summary>
        /// Lets go of the Kobold whose Done was refused, so it is not synced again; the early return skips the sync path's
        /// unregister, and a Kobold left registered would hold its files "in use".
        /// </summary>
        internal void ReleaseFinishedKobold(TaskRecord task, Kobold? kobold, string reason)
        {
            _drake._taskToKoboldMap.TryRemove(task.Id, out _);
            if (kobold != null && !string.IsNullOrEmpty(_drake._projectId) && _drake._sharedPlanningContext != null)
                _ = _drake._sharedPlanningContext.UnregisterAgentAsync(kobold.Id.ToString(), false, reason);
        }

        /// <summary>
        /// The failures of Wyrm's Critical verification steps (a build, a type check) in the task's workspace: empty when
        /// every step passed, none is configured, or there is no workspace.
        /// </summary>
        internal async Task<IReadOnlyList<string>> PostTaskVerificationFailuresAsync(Kobold? kobold, TaskRecord task, string? worktreePath)
        {
            var verificationSteps = _drake._wyrmRecommendation?.VerificationSteps?
                .Where(v => string.Equals(v.Priority?.Trim(), "Critical", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (verificationSteps == null || !verificationSteps.Any())
                return [];

            // Where the Kobold worked, as the acceptance check: in a worktree that is its code folder, not its root, where a
            // build found no project and a type check no tsconfig.json (TASK-357)
            var workspacePath = kobold?.Agent.Options.WorkingDirectory is { Length: > 0 } w ? w : _drake._worktrees.CodeFolderOrProjects(worktreePath);
            if (string.IsNullOrEmpty(workspacePath) || !Directory.Exists(workspacePath))
                return [];

            return await Drake.VerificationFailuresAsync(verificationSteps, workspacePath,
                _drake.CommandSandboxFor(task.ProjectId ?? _drake._projectId), _drake._logger);
        }

        internal async Task CommitTaskCompletionAsync(Kobold? kobold, TaskRecord task, string? worktreePath = null)
        {
            // Orphan recovery finishes a task with no live Kobold (TASK-286): the author is the task's agent type
            var agentType = kobold?.AgentType ?? (string.IsNullOrWhiteSpace(task.AssignedAgent) ? "coding" : task.AssignedAgent);
            if (_drake._gitService == null)
                return;

            try
            {
                // Use worktree path if available, otherwise fall back to project folder
                var commitFolder = worktreePath ?? _drake._worktrees.GetProjectFolder();
                if (string.IsNullOrEmpty(commitFolder))
                    return;

                if (!await _drake._gitService.IsGitInstalledAsync())
                    return;

                if (!await _drake._gitService.IsRepositoryAsync(commitFolder))
                    return;

                var currentBranch = await _drake._gitService.GetCurrentBranchAsync(commitFolder);

                // Stage all changes
                await _drake._gitService.StageAllAsync(commitFolder);

                // Create detailed commit message with context
                var commitMessage = BuildDetailedCommitMessage(agentType, task, currentBranch);

                // Commit with Kobold agent type as author
                var authorName = $"Kobold-{agentType}";
                var commitResult = await _drake._gitService.CommitChangesAsync(commitFolder, commitMessage, authorName, _drake._logger);

                if (commitResult == CommitResult.Committed)
                {
                    task.CommitFailed = false; // an earlier run's may have (TASK-394)
                    var projectInfo = _drake._projectId ?? "unknown project";
                    var taskSummary = task.Task.Length > 50 ? task.Task[..50] + "..." : task.Task;
                    _drake._logger?.LogInformation(
                        "✓ Git commit successful\n" +
                        "  Project: {ProjectId}\n" +
                        "  Branch: {Branch}\n" +
                        "  Task: {Task}\n" +
                        "  Agent: {AgentType}",
                        projectInfo, currentBranch ?? "current branch", taskSummary, agentType);

                    // Track commit SHA and output files for dependency context
                    var commitSha = await _drake._gitService.GetHeadShaAsync(commitFolder);
                    if (!string.IsNullOrEmpty(commitSha))
                    {
                        task.CommitSha = commitSha;
                        task.OutputFiles = (await _drake._gitService.GetFilesInCommitAsync(commitFolder, commitSha)).ToList();

                        _drake._logger?.LogDebug(
                            "Tracked {FileCount} output files for task {TaskId} (commit: {CommitSha})",
                            task.OutputFiles.Count, task.Id.ToString()[..8], commitSha[..8]);

                        // GAP 4 FIX: Register output files with SharedPlanningContextService
                        await RegisterOutputFilesWithContextAsync(kobold?.ImplementationPlan, task);

                        // The landed commit goes to the WAL, so a replay after a crash before the next save keeps the
                        // task Done with its commit rather than demoting it (TASK-286, CR-10)
                        await _drake._state.LogCommitAsync(task, commitSha);
                    }
                }
                else if (commitResult == CommitResult.NoChanges && kobold == null)
                {
                    task.CommitFailed = false;
                    // Recovery finishing a task found nothing left to commit: its work may already be in a commit made
                    // before a crash, so this is no sign the run did nothing (TASK-286)
                    _drake._logger?.LogInformation("Task {TaskId} finished by recovery: nothing left to commit",
                        task.Id[..Math.Min(8, task.Id.Length)]);
                }
                else if (commitResult == CommitResult.NoChanges && WorkIsCommitted(task))
                {
                    // A rerun rightly changes nothing when an earlier run or the task's fix task did the work (TASK-394)
                    task.CommitFailed = false;
                    _drake._logger?.LogInformation("Task {TaskId} changed nothing: its work is already committed",
                        task.Id[..Math.Min(8, task.Id.Length)]);
                }
                else if (commitResult == CommitResult.NoChanges)
                {
                    // Kobold reported success but produced no diff — this is wrong_approach territory.
                    // Demote the task to Failed so it gets retried / escalated instead of treated as Done.
                    _drake._logger?.LogError(
                        "Task {TaskId} marked Done by Kobold but produced no committable changes — demoting to Failed",
                        task.Id[..Math.Min(8, task.Id.Length)]);
                    task.CommitFailed = true;
                    await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent,
                        "Kobold reported success but workspace produced no diff. The task description may be impossible to satisfy or the Kobold wrote to the wrong location.");
                    await _drake.SaveTasksToFileAsync();
                }
                else // CommitResult.Failed
                {
                    _drake._logger?.LogError(
                        "git commit failed for task {TaskId} — code is staged but uncommitted; demoting to Failed",
                        task.Id[..Math.Min(8, task.Id.Length)]);
                    // A git failure is not retried as transient (TASK-286, CR-9): a rerun meets the same repository
                    task.CommitFailed = true;
                    await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent,
                        "git commit failed. Code may exist in the worktree (preserved for manual recovery) but is not in git history.",
                        category: ErrorClassifier.ErrorCategory.Permanent);
                    await _drake.SaveTasksToFileAsync();
                }
            }
            catch (Exception ex)
            {
                _drake._logger?.LogError(ex, "Git commit threw for task {TaskId} — demoting to Failed", task.Id);
                task.CommitFailed = true;
                await _drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, task.AssignedAgent,
                    $"git commit threw an exception: {ex.Message}", category: ErrorClassifier.ErrorCategory.Permanent);
                await _drake.SaveTasksToFileAsync();
            }
        }

        /// <summary>Whether the task's work can already be in a commit: its own from an earlier run, or its finished fix task's.</summary>
        private bool WorkIsCommitted(TaskRecord task) =>
            !string.IsNullOrEmpty(task.CommitSha)
            || _drake._taskTracker.GetAllTasks().Any(t => t.FixesTaskId == task.Id && t.Status == TaskStatus.Done);

        /// <summary>
        /// Registers output files from a completed task with SharedPlanningContextService (GAP 4 FIX)
        /// </summary>
        internal async Task RegisterOutputFilesWithContextAsync(KoboldImplementationPlan? plan, TaskRecord task)
        {
            if (_drake._sharedPlanningContext == null || string.IsNullOrEmpty(_drake._projectId))
                return;

            if (task.OutputFiles == null || !task.OutputFiles.Any())
                return;

            try
            {
                foreach (var filePath in task.OutputFiles)
                {
                    // Determine if this was a creation or modification
                    var isCreation = true; // Assume creation for now, could be enhanced with git diff analysis

                    // Infer purpose from implementation plan if available
                    var purpose = _drake._sharedPlanningContext.InferFilePurpose(filePath, plan);

                    // If no plan, create a basic purpose from the task description
                    if (plan == null && !string.IsNullOrEmpty(task.Task))
                    {
                        var taskPreview = task.Task.Length > 100 ? task.Task.Substring(0, 100) + "..." : task.Task;
                        purpose = $"Part of task: {taskPreview}";
                    }

                    await _drake._sharedPlanningContext.UpdateFileMetadataAsync(
                        _drake._projectId,
                        filePath,
                        purpose,
                        task.Id,
                        isCreation);
                }

                _drake._logger?.LogDebug(
                    "Registered {Count} output files with SharedPlanningContext for task {TaskId}",
                    task.OutputFiles.Count, task.Id[..Math.Min(8, task.Id.Length)]);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Failed to register output files with SharedPlanningContext for task {TaskId}", task.Id);
                // Non-critical, don't fail the workflow
            }
        }

        /// <summary>
        /// Builds a detailed commit message with task context, feature info, dependencies, and priority.
        /// Format follows conventional commit style with trailers for traceability.
        /// </summary>
        internal string BuildDetailedCommitMessage(string agentType, TaskRecord task, string? currentBranch)
        {
            var sb = new System.Text.StringBuilder();

            // Subject line: short description (max ~72 chars for git best practices)
            var taskDesc = task.Task;

            // Remove task ID prefix if present (e.g., "[abc123] Task name")
            var taskIdPrefixMatch = System.Text.RegularExpressions.Regex.Match(taskDesc, @"^\[[^\]]+\]\s*");
            if (taskIdPrefixMatch.Success)
            {
                taskDesc = taskDesc[taskIdPrefixMatch.Length..];
            }

            // Remove dependency suffix if present (e.g., "Task name (depends on: X)")
            var dependsSuffixMatch = System.Text.RegularExpressions.Regex.Match(taskDesc, @"\s*\(depends on:[^)]+\)\s*$");
            if (dependsSuffixMatch.Success)
            {
                taskDesc = taskDesc[..dependsSuffixMatch.Index];
            }

            // Truncate for subject line
            var subject = taskDesc.Length > 60 ? taskDesc[..57] + "..." : taskDesc;
            sb.AppendLine($"feat({agentType}): {subject}");
            sb.AppendLine();

            // Body: full task description if different from subject
            if (taskDesc.Length > 60)
            {
                sb.AppendLine(taskDesc);
                sb.AppendLine();
            }

            // Trailers for traceability (git trailer format)
            sb.AppendLine($"Task-Id: {task.Id}");
            sb.AppendLine($"Agent-Type: {agentType}");
            sb.AppendLine($"Priority: {task.Priority}");

            // Extract and add feature info
            var (featureId, featureName) = _drake.GetFeatureInfoForTask(task, currentBranch);
            if (!string.IsNullOrEmpty(featureId))
            {
                var featureDisplay = !string.IsNullOrEmpty(featureName)
                    ? $"{featureName} ({featureId[..Math.Min(8, featureId.Length)]})"
                    : featureId[..Math.Min(8, featureId.Length)];
                sb.AppendLine($"Feature: {featureDisplay}");
            }

            // Extract and add dependencies
            var dependencies = Drake.ExtractDependencies(task.Task);
            if (dependencies.Any())
            {
                sb.AppendLine($"Depends-On: {string.Join(", ", dependencies)}");
            }

            // Add project context if available
            if (!string.IsNullOrEmpty(_drake._projectId))
            {
                sb.AppendLine($"Project: {_drake._projectId[..Math.Min(8, _drake._projectId.Length)]}");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Finishes a task whose plan completed with no live Kobold to do it (orphan recovery, TASK-286, CR-8; a parallel
        /// run's last group, TASK-303) through the steps a live run's end takes: the
        /// Critical verification steps and the acceptance check (either may reopen, fail or park it), then Done through the
        /// WAL, the handoff note and the commit, in its feature worktree. It used to be set Done directly, leaving its work
        /// uncommitted for a later task's <c>git add -A</c>.
        /// </summary>
        internal async Task CompleteOrphanedTaskAsync(TaskRecord task)
        {
            var (_, worktreePath) = await _drake._worktrees.AcquireFeatureWorktreeAsync(task);
            try
            {
                if (!await PassesPostTaskVerificationAsync(task, null, worktreePath))
                    return;
                if (_drake.Acceptance != null && !await _drake._gate.PassesAcceptanceAsync(task, null, worktreePath))
                    return;

                _drake._committingTasks[task.Id] = 0;
                if (!await UnlessTakenAsync(task, null, () => _drake.UpdateTaskWithWalAsync(task, TaskStatus.Done, task.AssignedAgent)))
                    return;
                await WriteHandoffNoteAsync(task, null, worktreePath);
                await CommitTaskCompletionAsync(null, task, worktreePath);
            }
            finally
            {
                _drake._committingTasks.TryRemove(task.Id, out _);
                await _drake._worktrees.ReleaseWorktreeAsync(task, worktreePath);
            }
        }

        /// <summary>
        /// Stores what the finished task leaves for the tasks that depend on it (TASK-274). A note that cannot be written
        /// leaves none; the task stays Done.
        /// </summary>
        internal async Task WriteHandoffNoteAsync(TaskRecord task, Kobold? kobold, string? worktreePath = null)
        {
            if (_drake.HandoffNotes == null)
                return;
            var workspace = kobold?.Agent.Options.WorkingDirectory is { Length: > 0 } w ? w : _drake._worktrees.CodeFolderOrProjects(worktreePath);
            if (string.IsNullOrEmpty(workspace))
                return;
            task.HandoffNote = null; // an earlier run's describes work since redone (TASK-404)
            try
            {
                var projectId = _drake._projectId ?? task.ProjectId ?? "";
                var plan = _drake._planService == null || projectId.Length == 0 ? null : await _drake._planService.LoadPlanAsync(projectId, task.Id);
                var planned = plan?.Steps.SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify)).Distinct().ToList() ?? [];
                var outputs = plan?.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Output))
                    .Select(s => $"Step {s.Index} ({s.Title}): {s.Output}").ToList() ?? [];
                task.HandoffNote = await _drake.HandoffNotes.WriteAsync(
                    new Services.Checks.TaskCheckInput(task, workspace, projectId, planned), outputs);
                if (task.HandoffNote != null)
                    _drake._logger?.LogInformation("📝 Handoff note for task {TaskId}:\n{Note}", task.Id[..Math.Min(8, task.Id.Length)], task.HandoffNote);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "No handoff note for task {TaskId}", task.Id[..Math.Min(8, task.Id.Length)]);
            }
        }
    }
}
