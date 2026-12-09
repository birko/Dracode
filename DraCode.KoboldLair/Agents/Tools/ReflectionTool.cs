using System.Text.Json;
using Birko.AI.Orchestration.Models;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for Kobold self-reflection during plan execution.
    /// Captures progress assessments, detects stalls, and triggers escalations
    /// when confidence drops below threshold or progress stalls.
    /// </summary>
    public class ReflectionTool : Tool
    {
        // Per-run state, one tool instance per Kobold run (TASK-120): parallel Kobolds each record against their own plan.
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private readonly KoboldImplementationPlan _currentPlan;
        private readonly KoboldPlanService? _planService;
        private readonly ILogger? _logger;
        private readonly string? _currentProjectId;
        private readonly string? _currentTaskId;
        private readonly Guid _koboldId;
        private readonly string? _agentType;
        private readonly Action<EscalationAlert>? _onEscalation;
        private readonly ReflectionConfiguration? _config;
        private readonly RunEvents? _runEventSource;
        private readonly Guid _runId;
        // The task's spend (TASK-027); null when spend-aware reflection is off
        private readonly Func<CancellationToken, Task<SpendSnapshot?>>? _spendLookup;

        /// <summary>How reflect's spend escalation starts (TASK-027).</summary>
        public const string SpendAheadPrefix = "Spend ahead of progress: ";

        /// <summary>Whether <paramref name="plan"/> already holds reflect's spend escalation (TASK-027).</summary>
        public static bool SpendEscalationRaised(KoboldImplementationPlan plan) =>
            plan.Escalations.Any(e => e.Source == EscalationSource.ReflectionTool
                                      && e.Summary?.StartsWith(SpendAheadPrefix, StringComparison.Ordinal) == true);

        public ReflectionTool(
            KoboldImplementationPlan plan,
            KoboldPlanService? planService,
            ILogger? logger,
            string? projectId,
            string? taskId,
            Guid koboldId,
            string? agentType,
            Action<EscalationAlert>? onEscalation,
            ReflectionConfiguration? config,
            RunEvents? runEventSource = null,
            Guid runId = default,
            Func<CancellationToken, Task<SpendSnapshot?>>? spendLookup = null)
        {
            _spendLookup = spendLookup;
            _currentPlan = plan;
            _planService = planService;
            _logger = logger;
            _currentProjectId = projectId ?? plan.ProjectId;
            _currentTaskId = taskId ?? plan.TaskId;
            _koboldId = koboldId;
            _agentType = agentType;
            _onEscalation = onEscalation;
            _config = config;
            _runEventSource = runEventSource;
            _runId = runId;
        }

        public override string Name => "reflect";

        public override string Description => @"Report your self-assessment of current progress. Call this tool at checkpoints to report your confidence, progress, and any blockers.

Parameters:
- progress_percent (required): Your estimate of overall step completion (0-100)
- blockers (optional): Description of any obstacles preventing progress
- confidence_percent (required): Your confidence this approach will succeed (0-100)
- decision (required): ""continue"" (keep going), ""pivot"" (change approach), or ""escalate"" (need help from upstream)
- escalation_type (optional, required if decision is ""escalate""): ""task_infeasible"", ""missing_dependency"", ""needs_split"", ""wrong_approach"", or ""wrong_agent_type""
- adjustment (optional): Description of what you're changing if pivoting
- suggested_agent_type (optional, with ""wrong_agent_type""): the agent type that should take the task instead, e.g. ""python""

Returns: Guidance on remaining budget, escalation status, and next steps.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                progress_percent = new
                {
                    type = "integer",
                    description = "Estimate of overall step completion (0-100)"
                },
                blockers = new
                {
                    type = "string",
                    description = "Description of any obstacles"
                },
                confidence_percent = new
                {
                    type = "integer",
                    description = "Confidence this approach will succeed (0-100)"
                },
                decision = new
                {
                    type = "string",
                    @enum = new[] { "continue", "pivot", "escalate" },
                    description = "Your decision: continue, pivot approach, or escalate"
                },
                escalation_type = new
                {
                    type = "string",
                    @enum = new[] { "task_infeasible", "missing_dependency", "needs_split", "wrong_approach", "wrong_agent_type" },
                    description = "Type of escalation (required if decision is 'escalate')"
                },
                adjustment = new
                {
                    type = "string",
                    description = "What you're changing if pivoting"
                },
                suggested_agent_type = new
                {
                    type = "string",
                    description = "With wrong_agent_type: the agent type that should take the task instead (e.g. python, react)"
                }
            },
            required = new[] { "progress_percent", "confidence_percent", "decision" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
        {
            try
            {
                var progressPercent = ParseInt(arguments, "progress_percent");
                var confidencePercent = ParseInt(arguments, "confidence_percent");
                var decisionStr = ParseString(arguments, "decision") ?? "continue";
                var blockers = ParseString(arguments, "blockers");
                var escalationTypeStr = ParseString(arguments, "escalation_type");
                var adjustment = ParseString(arguments, "adjustment");
                var suggestedAgentType = ParseString(arguments, "suggested_agent_type");

                var decision = decisionStr.ToLowerInvariant() switch
                {
                    "continue" => ReflectionDecision.Continue,
                    "pivot" => ReflectionDecision.Pivot,
                    "escalate" => ReflectionDecision.Escalate,
                    _ => ReflectionDecision.Continue
                };

                EscalationType? escalationType = escalationTypeStr?.ToLowerInvariant() switch
                {
                    "task_infeasible" => EscalationType.TaskInfeasible,
                    "missing_dependency" => EscalationType.MissingDependency,
                    "needs_split" => EscalationType.NeedsSplit,
                    "wrong_approach" => EscalationType.WrongApproach,
                    "wrong_agent_type" => EscalationType.WrongAgentType,
                    _ => null
                };

                await _semaphore.WaitAsync(cancellationToken);
                try
                {
                    var currentStepIndex = _currentPlan.CurrentStepIndex + 1; // 1-based for display

                    // Create reflection entry
                    var entry = new ReflectionEntry
                    {
                        Iteration = _currentPlan.ExecutionLog.Count,
                        StepIndex = currentStepIndex,
                        ProgressPercent = progressPercent,
                        Blockers = Services.ReflectionBlockers.Meaningful(blockers), // "None" is no blocker (TASK-261)
                        ConfidencePercent = confidencePercent,
                        Decision = decision,
                        EscalationType = escalationType,
                        Adjustment = adjustment
                    };
                    _currentPlan.Reflections.Add(entry);
                    EscalationAlert? raisedAlert = null;

                    var config = _config ?? new ReflectionConfiguration();
                    var shouldEscalate = false;
                    EscalationType autoEscalationType = EscalationType.WrongApproach;
                    string escalationReason = "";

                    // Stall detection: check if last N reflections show no progress
                    var stallCount = config.StallDetectionCount;
                    var recentReflections = _currentPlan.Reflections
                        .Where(r => r.StepIndex == currentStepIndex)
                        .TakeLast(stallCount)
                        .ToList();

                    if (recentReflections.Count >= stallCount)
                    {
                        var progressValues = recentReflections.Select(r => r.ProgressPercent).ToList();
                        // Flat at 100% is a finished step, not a stuck one (TASK-182)
                        var isStalled = progressValues.Last() <= progressValues.First() && progressValues.Last() < 100;
                        if (isStalled)
                        {
                            shouldEscalate = true;
                            autoEscalationType = EscalationType.WrongApproach;
                            escalationReason = $"Progress stalled: last {stallCount} reflections show no advancement ({string.Join("→", progressValues)}%)";
                            _logger?.LogWarning(
                                "Stall detected for Kobold {KoboldId} on step {StepIndex}: progress {Progress}",
                                _koboldId.ToString()[..8], currentStepIndex, string.Join("→", progressValues));
                        }
                    }

                    // Low confidence check
                    if (confidencePercent < config.EscalationConfidenceThreshold)
                    {
                        shouldEscalate = true;
                        autoEscalationType = escalationType ?? EscalationType.WrongApproach;
                        escalationReason = $"Confidence ({confidencePercent}%) below threshold ({config.EscalationConfidenceThreshold}%)";
                    }

                    // Explicit escalation request
                    if (decision == ReflectionDecision.Escalate)
                    {
                        shouldEscalate = true;
                        autoEscalationType = escalationType ?? EscalationType.WrongApproach;
                        escalationReason = $"Kobold requested escalation: {blockers ?? "no details"}";
                    }

                    // The task's real spend against its budget (TASK-027): shown, and escalated when it runs ahead of progress
                    var spendLine = "";
                    if (_spendLookup != null)
                    {
                        SpendSnapshot? spend = null;
                        try
                        {
                            spend = await _spendLookup(cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger?.LogWarning(ex, "Could not read the task's spend for reflection");
                        }
                        if (spend != null)
                        {
                            var pressure = SpendPressure.Assess(spend, _currentPlan.ProgressPercentage);
                            spendLine = $"\nSpend: {pressure.Evidence}";
                            // Once per plan: a later run of the same plan only repeats it, and a reshape (split, rewrite,
                            // another agent type) starts a new plan, which may raise it again
                            if (pressure.IsAhead && !shouldEscalate && !SpendEscalationRaised(_currentPlan))
                            {
                                shouldEscalate = true;
                                autoEscalationType = EscalationType.NeedsSplit;
                                escalationReason = SpendAheadPrefix + pressure.Evidence;
                            }
                        }
                    }

                    // Create and dispatch escalation alert if needed
                    string escalationStatus = "";
                    if (shouldEscalate && config.Enabled)
                    {
                        var alert = new EscalationAlert
                        {
                            ProjectId = _currentProjectId ?? _currentPlan.ProjectId,
                            TaskId = _currentTaskId ?? _currentPlan.TaskId,
                            WorkerId = _koboldId.ToString(),
                            AgentType = _agentType ?? "",
                            Source = EscalationSource.ReflectionTool,
                            Type = autoEscalationType,
                            Summary = escalationReason,
                            // Who should take the task instead (TASK-258)
                            SuggestedAgentType = autoEscalationType == EscalationType.WrongAgentType ? suggestedAgentType : null,
                            ReflectionHistory = _currentPlan.Reflections
                                .Where(r => r.StepIndex == currentStepIndex)
                                .ToList()
                        };
                        _currentPlan.Escalations.Add(alert);
                        raisedAlert = alert;

                        _logger?.LogWarning(
                            "Escalation raised for Kobold {KoboldId}: {Type} - {Summary}",
                            _koboldId.ToString()[..8], autoEscalationType, escalationReason);

                        // Persist plan IMMEDIATELY before invoking callback to prevent
                        // escalation data loss if callback fails or server crashes
                        if (_planService != null && !string.IsNullOrEmpty(_currentPlan.ProjectId))
                        {
                            try
                            {
                                await _planService.SavePlanAsync(_currentPlan);
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogWarning(ex, "Failed to persist plan before escalation dispatch");
                            }
                        }

                        try
                        {
                            _onEscalation?.Invoke(alert);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogError(ex, "Error invoking escalation callback");
                        }

                        escalationStatus = $"\n\n⚠️ ESCALATION RAISED: {autoEscalationType} - {escalationReason}\nDrake has been notified and may intervene.";
                    }
                    // Save plan (debounced) for non-escalation reflections
                    else if (_planService != null && !string.IsNullOrEmpty(_currentPlan.ProjectId))
                    {
                        try
                        {
                            await _planService.SavePlanDebouncedAsync(_currentPlan);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(ex, "Failed to save plan after reflection");
                        }
                    }

                    // Build guidance response
                    var completedSteps = _currentPlan.CompletedStepsCount;
                    var totalSteps = _currentPlan.Steps.Count;
                    var planProgress = _currentPlan.ProgressPercentage;

                    // Publish to the per-run telemetry stream (TASK-037). Non-blocking; no-op if no subscriber.
                    _runEventSource?.Publish(new Events.Run.ReflectionEvent
                    {
                        RunId = _runId,
                        KoboldId = _koboldId,
                        ProjectId = _currentProjectId,
                        TaskId = _currentTaskId,
                        AgentType = _agentType ?? "",
                        Entry = entry,
                        Escalation = raisedAlert
                    });

                    var pivotNote = decision == ReflectionDecision.Pivot && !string.IsNullOrEmpty(adjustment)
                        ? $"\n\nPivot acknowledged: {adjustment}. Proceed with your adjusted approach."
                        : "";

                    return $@"Reflection recorded for step {currentStepIndex}.

Plan progress: {completedSteps}/{totalSteps} steps ({planProgress}%)
Step progress: {progressPercent}%
Confidence: {confidencePercent}%
Decision: {decision}{spendLine}{pivotNote}{escalationStatus}

Continue working on your current step. Call `update_plan_step` when complete.";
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
                return $"Error recording reflection: {ex.Message}";
            }
        }

        private static int ParseInt(Dictionary<string, object> arguments, string key)
        {
            if (!arguments.TryGetValue(key, out var val)) return 0;
            if (val is JsonElement je) return je.GetInt32();
            if (val is int i) return i;
            if (val is long l) return (int)l;
            if (int.TryParse(val?.ToString(), out var parsed)) return parsed;
            return 0;
        }

        private static string? ParseString(Dictionary<string, object> arguments, string key)
        {
            if (!arguments.TryGetValue(key, out var val) || val == null) return null;
            if (val is JsonElement je) return je.GetString();
            return val.ToString();
        }
    }
}
