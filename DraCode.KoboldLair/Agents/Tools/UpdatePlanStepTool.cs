using System.Text.Json;
using Birko.AI.Orchestration.Models;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Step dependency status for blocking downstream steps
    /// </summary>
    public enum StepBlockedStatus
    {
        Ready,
        BlockedByFailure
    }
    /// <summary>
    /// Tool for updating implementation plan step status during execution.
    /// Kobolds use this tool to mark steps as completed, failed, or skipped.
    /// The plan is automatically saved after each update for resumability.
    /// </summary>
    public class UpdatePlanStepTool : Tool
    {
        // Per-run state, one tool instance per Kobold run (TASK-120): parallel Kobolds each update their own plan.
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private readonly KoboldImplementationPlan _currentPlan;
        private readonly KoboldPlanService? _planService;
        private readonly SharedPlanningContextService? _sharedPlanningContext;
        private readonly string? _currentTaskId;
        private readonly string? _currentProjectId;
        private readonly ILogger? _logger;
        private readonly RunEvents? _runEventSource;
        private readonly Guid _runId;
        private readonly Guid _koboldId;
        private readonly string? _agentType;

        public UpdatePlanStepTool(
            KoboldImplementationPlan plan,
            KoboldPlanService? service,
            ILogger? logger = null,
            SharedPlanningContextService? sharedPlanningContext = null,
            string? projectId = null,
            string? taskId = null,
            RunEvents? runEventSource = null,
            Guid runId = default,
            Guid koboldId = default,
            string? agentType = null,
            IPlanCoherenceCheck? coherenceCheck = null,
            Action<EscalationAlert>? onEscalation = null)
        {
            _coherenceCheck = coherenceCheck;
            _onEscalation = onEscalation;
            _currentPlan = plan;
            _planService = service;
            _logger = logger;
            _sharedPlanningContext = sharedPlanningContext;
            _currentProjectId = projectId ?? plan.ProjectId;
            _currentTaskId = taskId ?? plan.TaskId;
            _runEventSource = runEventSource;
            _runId = runId;
            _koboldId = koboldId;
            _agentType = agentType;
        }

        // The cross-step coherence check (TASK-028); null when Planning:CoherenceCheck is off
        private readonly IPlanCoherenceCheck? _coherenceCheck;
        private readonly Action<EscalationAlert>? _onEscalation;

        public override string Name => "update_plan_step";

        public override string Description => @"Update the status of a step in your implementation plan.

IMPORTANT: You MUST call this tool after completing each step in your plan to track progress.
This ensures the plan is saved and can be resumed if interrupted.

Parameters:
- step_index (required): The step number (1-based) to update
- status (required): The new status - one of: ""completed"", ""failed"", ""skipped""
- output (optional): A brief summary of what was done or why it failed/was skipped

Returns: Confirmation of the update with current plan progress.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                step_index = new
                {
                    type = "integer",
                    description = "The step number (1-based) to update"
                },
                status = new
                {
                    type = "string",
                    @enum = new[] { "completed", "failed", "skipped" },
                    description = "The new status for the step"
                },
                output = new
                {
                    type = "string",
                    description = "Brief summary of what was done or reason for failure/skip"
                }
            },
            required = new[] { "step_index", "status" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
        {
            try
            {
                // Get step index
                if (!arguments.TryGetValue("step_index", out var stepIndexObj))
                {
                    return "Error: 'step_index' parameter is required";
                }

                int stepIndex;
                if (stepIndexObj is JsonElement jsonElement)
                {
                    stepIndex = jsonElement.GetInt32();
                }
                else if (stepIndexObj is int intVal)
                {
                    stepIndex = intVal;
                }
                else if (stepIndexObj is long longVal)
                {
                    stepIndex = (int)longVal;
                }
                else if (!int.TryParse(stepIndexObj?.ToString(), out stepIndex))
                {
                    return "Error: 'step_index' must be an integer";
                }

                // Get status
                if (!arguments.TryGetValue("status", out var statusObj) || statusObj == null)
                {
                    return "Error: 'status' parameter is required";
                }

                var statusStr = statusObj is JsonElement statusElement
                    ? statusElement.GetString()
                    : statusObj.ToString();

                if (string.IsNullOrEmpty(statusStr))
                {
                    return "Error: 'status' parameter is required";
                }

                // Get optional output
                string? output = null;
                if (arguments.TryGetValue("output", out var outputObj) && outputObj != null)
                {
                    output = outputObj is JsonElement outputElement
                        ? outputElement.GetString()
                        : outputObj.ToString();
                }

                // Parse status
                StepStatus newStatus = statusStr.ToLowerInvariant() switch
                {
                    "completed" => StepStatus.Completed,
                    "failed" => StepStatus.Failed,
                    "skipped" => StepStatus.Skipped,
                    _ => throw new ArgumentException($"Invalid status '{statusStr}'. Must be 'completed', 'failed', or 'skipped'.")
                };

                // Update the plan
                await _semaphore.WaitAsync(cancellationToken);
                try
                {
                    // Find the step (1-based index from user, 0-based in list)
                    var arrayIndex = stepIndex - 1;
                    if (arrayIndex < 0 || arrayIndex >= _currentPlan.Steps.Count)
                    {
                        return $"Error: Step {stepIndex} does not exist. Valid steps are 1 to {_currentPlan.Steps.Count}.";
                    }

                    var step = _currentPlan.Steps[arrayIndex];
                    var dependentStepsSkipped = 0;

                    // Track if step was reset for retry
                    var wasResetForRetry = false;

                    // Update step status
                    // A step naming files is completed only when they are there and hold something (TASK-283): the
                    // model's word alone completed steps whose files were missing or empty
                    if (newStatus == StepStatus.Completed
                        && StepFileEvidence.Problems(step, workingDirectory, writtenThisRun: false) is { Count: > 0 } missing)
                    {
                        return $"Error: Step {stepIndex} is not completed: {string.Join("; ", missing)}. Write the step's " +
                               "files first, or mark it failed or skipped with the reason.";
                    }

                    switch (newStatus)
                    {
                        case StepStatus.Completed:
                            step.Complete(output);
                            _currentPlan.AddLogEntry($"Step {stepIndex} ({step.Title}) completed");
                            _logger?.LogInformation("Plan step {StepIndex}/{TotalSteps} completed: {StepTitle} at {Timestamp:o}",
                                stepIndex, _currentPlan.Steps.Count, step.Title, DateTime.UtcNow);
                            break;
                        case StepStatus.Failed:
                            // A transient error with retries left goes back to Pending; anything else fails the step
                            var errorCategory = ErrorClassifier.Classify(output);
                            var isTransient = errorCategory == ErrorClassifier.ErrorCategory.Transient;
                            if (step.RetryOrFail(output, ErrorClassifier.ToStepCategory(errorCategory), isTransient))
                            {
                                wasResetForRetry = true;

                                _currentPlan.AddLogEntry($"Step {stepIndex} ({step.Title}) failed with transient error, scheduled for retry ({step.RetryCount}/{step.MaxRetries})");
                                _logger?.LogWarning(
                                    "🔄 Plan step {StepIndex}/{TotalSteps} failed with transient error, retry {RetryCount}/{MaxRetries}: {StepTitle} - {Reason} at {Timestamp:o}",
                                    stepIndex, _currentPlan.Steps.Count, step.RetryCount, step.MaxRetries, step.Title, output ?? "No reason provided", DateTime.UtcNow);
                            }
                            else
                            {
                                // RetryOrFail failed the step: ErrorMessage says why (retries exhausted, or the error)
                                var reason = step.ErrorMessage;
                                _currentPlan.AddLogEntry($"Step {stepIndex} ({step.Title}) failed: {reason ?? "No reason provided"}");
                                _logger?.LogError("Plan step {StepIndex}/{TotalSteps} failed: {StepTitle} - {Reason} (Category: {ErrorCategory}, Retries: {RetryCount}) at {Timestamp:o}",
                                    stepIndex, _currentPlan.Steps.Count, step.Title, reason ?? "No reason provided", errorCategory, step.RetryCount, DateTime.UtcNow);

                                // Automatically skip dependent steps when a step fails permanently
                                dependentStepsSkipped = SkipDependentSteps(step, stepIndex, reason);
                                if (dependentStepsSkipped > 0)
                                {
                                    _currentPlan.AddLogEntry($"{dependentStepsSkipped} dependent step(s) automatically skipped due to failed step {stepIndex}");
                                    _logger?.LogWarning("Auto-skipped {SkippedCount} dependent steps after step {StepIndex} failed at {Timestamp:o}",
                                        dependentStepsSkipped, stepIndex, DateTime.UtcNow);
                                }
                            }
                            break;
                        case StepStatus.Skipped:
                            step.Skip(output);
                            _currentPlan.AddLogEntry($"Step {stepIndex} ({step.Title}) skipped: {output ?? "No reason provided"}");
                            _logger?.LogInformation("Plan step {StepIndex}/{TotalSteps} skipped: {StepTitle} - {Reason} at {Timestamp:o}",
                                stepIndex, _currentPlan.Steps.Count, step.Title, output ?? "No reason provided", DateTime.UtcNow);
                            break;
                    }

                    // Advance current step index if this was the current step and it's done (not reset for retry)
                    if (arrayIndex == _currentPlan.CurrentStepIndex &&
                        (newStatus == StepStatus.Completed || newStatus == StepStatus.Skipped) &&
                        !wasResetForRetry)
                    {
                        _currentPlan.AdvanceToNextStep();
                        _logger?.LogDebug("Plan advanced to step {CurrentStep}/{TotalSteps} at {Timestamp:o}",
                            _currentPlan.CurrentStepIndex + 1, _currentPlan.Steps.Count, DateTime.UtcNow);
                    }

                    // Publish to the per-run telemetry stream (TASK-037). Non-blocking; no-op if no subscriber.
                    _runEventSource?.Publish(new Events.Run.PlanStepUpdatedEvent
                    {
                        RunId = _runId,
                        KoboldId = _koboldId,
                        ProjectId = _currentProjectId,
                        TaskId = _currentTaskId,
                        AgentType = _agentType ?? "",
                        StepIndex = stepIndex,
                        Status = newStatus,
                        Output = output,
                        CompletedSteps = _currentPlan.CompletedStepsCount,
                        TotalSteps = _currentPlan.Steps.Count
                    });

                    // Save the plan using debounced write to coalesce rapid updates from parallel Kobolds
                    if (_planService != null && !string.IsNullOrEmpty(_currentPlan.ProjectId))
                    {
                        try
                        {
                            // Use debounced save (non-blocking, coalesces writes)
                            await _planService.SavePlanDebouncedAsync(_currentPlan);
                        }
                        catch (Exception ex)
                        {
                            // Log but don't fail - the in-memory state is still updated
                            _logger?.LogWarning(ex, "Failed to enqueue plan save at {Timestamp:o}", DateTime.UtcNow);
                        }
                    }

                    // Update planning context with file metadata and persist after each step completion
                    if (_sharedPlanningContext != null && !string.IsNullOrEmpty(_currentProjectId) && newStatus == StepStatus.Completed)
                    {
                        try
                        {
                            // Update file registry for files created in this step
                            foreach (var filePath in step.FilesToCreate)
                            {
                                var purpose = _sharedPlanningContext.GenerateFilePurpose(
                                    filePath,
                                    step,
                                    _currentPlan.TaskDescription,
                                    isCreation: true);
                                await _sharedPlanningContext.UpdateFileMetadataAsync(
                                    _currentProjectId,
                                    filePath,
                                    purpose,
                                    _currentTaskId ?? _currentPlan.TaskId,
                                    isCreation: true);
                            }

                            // Update file registry for files modified in this step
                            foreach (var filePath in step.FilesToModify)
                            {
                                var purpose = _sharedPlanningContext.GenerateFilePurpose(
                                    filePath,
                                    step,
                                    _currentPlan.TaskDescription,
                                    isCreation: false);
                                await _sharedPlanningContext.UpdateFileMetadataAsync(
                                    _currentProjectId,
                                    filePath,
                                    purpose,
                                    _currentTaskId ?? _currentPlan.TaskId,
                                    isCreation: false);
                            }

                            // Register API signatures for cross-branch visibility
                            var apiExtensions = new HashSet<string> { ".ts", ".js", ".cs", ".py" };
                            foreach (var filePath in step.FilesToCreate.Concat(step.FilesToModify))
                            {
                                var ext = Path.GetExtension(filePath).ToLowerInvariant();
                                if (!apiExtensions.Contains(ext)) continue;

                                // Try to read the file from the working directory
                                var fullPath = Path.Combine(workingDirectory, filePath);
                                if (!File.Exists(fullPath)) continue;

                                try
                                {
                                    var content = File.ReadAllText(fullPath);
                                    var signatures = Kobold.ExtractApiSignaturesFromContent(content, ext);
                                    if (signatures.Count > 0)
                                    {
                                        await _sharedPlanningContext.RegisterModuleExportsAsync(
                                            _currentProjectId, filePath, signatures);
                                    }
                                }
                                catch { /* best effort — don't fail step completion */ }
                            }

                            _logger?.LogDebug(
                                "Planning context updated after step {StepIndex} completion (created: {CreatedCount}, modified: {ModifiedCount})",
                                stepIndex, step.FilesToCreate.Count, step.FilesToModify.Count);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Log but don't fail - the main plan update succeeded
                            _logger?.LogWarning(ex, "Failed to update planning context after step {StepIndex} at {Timestamp:o}", stepIndex, DateTime.UtcNow);
                        }
                    }

                    // The later steps still hold? Checked on a step that failed for good, was skipped, or completed with
                    // output a later step uses (TASK-028)
                    var coherenceInfo = wasResetForRetry ? "" : await CheckCoherenceAsync(step, newStatus, workingDirectory, cancellationToken);

                    // Build response
                    var completedCount = _currentPlan.CompletedStepsCount;
                    var totalSteps = _currentPlan.Steps.Count;
                    var progress = _currentPlan.ProgressPercentage;

                    // Handle retry case with special response including error reflection prompt
                    if (wasResetForRetry)
                    {
                        return $@"🔄 Step {stepIndex} failed with transient error - RETRY SCHEDULED

Retry attempt: {step.RetryCount}/{step.MaxRetries}
Error: {step.ErrorMessage ?? "Unknown error"}

**ERROR ANALYSIS REQUIRED** before retrying:
```
ERROR ANALYSIS:
- What happened: [describe the specific failure]
- Root cause: [why did this fail?]
- Strategy adjustment: [what will you do differently?]
```

After analyzing, retry Step {stepIndex} ({step.Title}) with your adjusted approach.

Progress: {completedCount}/{totalSteps} steps ({progress}%)";
                    }

                    var statusIcon = newStatus switch
                    {
                        StepStatus.Completed => "✅",
                        StepStatus.Failed => "❌",
                        StepStatus.Skipped => "⏭️",
                        _ => "?"
                    };

                    var nextStepInfo = "";
                    var blockedInfo = "";

                    // If step failed and dependent steps were skipped, inform about it
                    if (newStatus == StepStatus.Failed && dependentStepsSkipped > 0)
                    {
                        blockedInfo = $"\n\n⚠️ {dependentStepsSkipped} dependent step(s) have been automatically skipped because they depend on files from this failed step.";

                        // Get list of skipped steps
                        var skippedSteps = _currentPlan.Steps
                            .Where(s => s.Status == StepStatus.Skipped && s.Index > step.Index && s.Output?.Contains($"failed step {stepIndex}") == true)
                            .Select(s => $"  - Step {s.Index}: {s.Title}")
                            .ToList();

                        if (skippedSteps.Count > 0)
                        {
                            blockedInfo += "\nSkipped steps:\n" + string.Join("\n", skippedSteps);
                        }
                    }

                    // Add retry exhaustion info if step failed after retries
                    if (newStatus == StepStatus.Failed && step.RetryCount > 0)
                    {
                        blockedInfo = $"\n\n⚠️ Step failed after {step.RetryCount} retry attempt(s). Error category: {step.ErrorCategory}" + blockedInfo;
                    }

                    if (_currentPlan.HasMoreSteps)
                    {
                        // Find next executable step (skip already skipped/failed ones)
                        var nextStep = _currentPlan.Steps
                            .FirstOrDefault(s => s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress);

                        if (nextStep != null)
                        {
                            nextStepInfo = $"\n\nNext step: Step {nextStep.Index} - {nextStep.Title}";
                        }
                        else
                        {
                            // All remaining steps are either done or blocked
                            var pendingCount = _currentPlan.Steps.Count(s => s.Status == StepStatus.Pending);
                            if (pendingCount == 0)
                            {
                                // A failed step fails the task (TASK-282): say so, rather than "complete"
                                var unsucceeded = _currentPlan.Steps.Where(s => !RunOutcomePolicy.Succeeded(s)).Select(s => s.Index).ToList();
                                nextStepInfo = unsucceeded.Count == 0
                                    ? "\n\nAll steps finished! Plan execution complete."
                                    : $"\n\nNo step is left to run, but step(s) {string.Join(", ", unsucceeded)} did not succeed, so the task will end as failed. " +
                                      "If you can still do that work, do it and mark the step completed.";
                            }
                        }
                    }
                    else
                    {
                        nextStepInfo = "\n\nAll steps completed! Plan execution finished.";
                    }

                    return $@"{statusIcon} Step {stepIndex} marked as {statusStr}

Progress: {completedCount}/{totalSteps} steps ({progress}%){blockedInfo}{coherenceInfo}{nextStepInfo}";
                }
                finally
                {
                    _semaphore.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error updating plan step: {ex.Message}";
            }
        }

        /// <summary>
        /// Runs the coherence check after <paramref name="step"/> became <paramref name="status"/> when one is due, and
        /// applies its verdict (TASK-028): the note for the Kobold, or "" when nothing changed. A revision too large to
        /// make in place, or one that would revise a step the check already revised, is escalated as WrongApproach.
        /// </summary>
        private async Task<string> CheckCoherenceAsync(ImplementationStep step, StepStatus status, string workingDirectory,
            CancellationToken cancellationToken)
        {
            if (_coherenceCheck == null)
                return "";
            var toCheck = PlanCoherence.ToCheck(_currentPlan, step, status);
            if (toCheck.Count == 0)
                return "";

            var verdict = await _coherenceCheck.CheckAsync(_currentPlan, step, status, toCheck, workingDirectory, cancellationToken);
            if (verdict == null)
            {
                _logger?.LogWarning("The coherence check after step {Step} gave no usable answer; the plan goes on unchanged", step.Index);
                return "";
            }
            var outcome = PlanCoherence.Apply(_currentPlan, step, toCheck, verdict);
            switch (outcome.Kind)
            {
                case CoherenceOutcomeKind.Revised:
                    _logger?.LogInformation("Coherence check after step {Step} revised step(s) {Revised}", step.Index, string.Join(", ", outcome.Revised));
                    await SaveAfterCoherenceAsync(immediately: false);
                    return "\n\n" + outcome.Note;

                case CoherenceOutcomeKind.Escalate:
                    var alert = new EscalationAlert
                    {
                        ProjectId = _currentProjectId ?? _currentPlan.ProjectId,
                        TaskId = _currentTaskId ?? _currentPlan.TaskId,
                        WorkerId = _koboldId.ToString(),
                        AgentType = _agentType ?? "",
                        Source = EscalationSource.ReflectionTool,
                        Type = EscalationType.WrongApproach,
                        Summary = outcome.Note,
                        ReflectionHistory = _currentPlan.Reflections.TakeLast(5).ToList()
                    };
                    _currentPlan.Escalations.Add(alert);
                    _logger?.LogWarning("Coherence check escalated after step {Step}: {Summary}", step.Index, outcome.Note);
                    // Saved before Drake hears it, as reflect does, so the alert is not lost with a failed callback
                    await SaveAfterCoherenceAsync(immediately: true);
                    try
                    {
                        _onEscalation?.Invoke(alert);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Error invoking escalation callback after the coherence check");
                    }
                    return $"\n\n⚠️ ESCALATION RAISED: WrongApproach - {outcome.Note}\nDrake has been notified and will revise the remaining plan.";

                default:
                    return "";
            }
        }

        private async Task SaveAfterCoherenceAsync(bool immediately)
        {
            if (_planService == null || string.IsNullOrEmpty(_currentPlan.ProjectId))
                return;
            try
            {
                if (immediately)
                    await _planService.SavePlanAsync(_currentPlan);
                else
                    await _planService.SavePlanDebouncedAsync(_currentPlan);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to save the plan after the coherence check");
            }
        }

        /// <summary>
        /// Skips steps that depend on the failed step.
        /// Uses file dependency analysis to determine which steps need to be skipped.
        /// </summary>
        /// <param name="failedStep">The step that failed</param>
        /// <param name="failedStepIndex">1-based index of the failed step</param>
        /// <param name="failureReason">Why the step failed</param>
        /// <returns>Number of steps that were skipped</returns>
        private int SkipDependentSteps(ImplementationStep failedStep, int failedStepIndex, string? failureReason)
        {
            var skippedCount = 0;
            var analyzer = new Birko.AI.Orchestration.Services.StepDependencyAnalyzer();

            // Get files that the failed step was supposed to create or modify
            var failedStepOutputFiles = new HashSet<string>(
                failedStep.FilesToCreate.Concat(failedStep.FilesToModify),
                StringComparer.OrdinalIgnoreCase
            );

            if (failedStepOutputFiles.Count == 0)
            {
                return 0; // No files to check dependencies against
            }

            // Check all subsequent pending steps for dependencies on the failed step
            foreach (var step in _currentPlan.Steps.Where(s => s.Index > failedStep.Index && s.Status == StepStatus.Pending))
            {
                // Check if this step depends on files the failed step was supposed to create/modify
                var dependsOnFailedStep = analyzer.HasDependency(failedStep, step);

                // Also check if this step tries to modify files the failed step was supposed to create
                var modifiesFailedOutput = step.FilesToModify.Any(f =>
                    failedStep.FilesToCreate.Contains(f, StringComparer.OrdinalIgnoreCase));

                if (dependsOnFailedStep || modifiesFailedOutput)
                {
                    var reason = $"Blocked: dependency on failed step {failedStepIndex} ({failedStep.Title}). " +
                                 $"Original failure: {failureReason ?? "No reason provided"}";
                    step.Skip(reason);
                    _currentPlan.AddLogEntry($"Step {step.Index} ({step.Title}) skipped - depends on failed step {failedStepIndex}");
                    _logger?.LogWarning(
                        "🟠 Step {StepIndex} ({StepTitle}) auto-skipped due to dependency on failed step {FailedStepIndex} at {Timestamp:o}",
                        step.Index, step.Title, failedStepIndex, DateTime.UtcNow);
                    skippedCount++;
                }
            }

            return skippedCount;
        }
    }
}
