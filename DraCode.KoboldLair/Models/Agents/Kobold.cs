using DraCode.KoboldLair.Models.Tasks;
using Birko.AI.Orchestration.Models;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Agents;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using Birko.AI.Orchestration.Validation;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// Represents a Kobold worker agent that works on a specific task.
    /// Each Kobold is dedicated to one task and tracks its own status.
    /// Supports implementation plans for resumability and visibility.
    /// </summary>
    public partial class Kobold
    {
        private readonly ILogger<Kobold>? _logger;
        private readonly StepValidationService _validationService;
        private SharedPlanningContextService? _sharedPlanningContext;
        private RunEvents? _runEventSource;
        private Specification? _specification;

        /// <summary>
        /// Phase 4: Indices of steps assigned to this Kobold for parallel execution (0-based).
        /// Null means this Kobold executes all steps (sequential mode).
        /// </summary>
        private List<int>? _assignedStepIndices;

        /// <summary>
        /// Unique identifier for this Kobold
        /// </summary>
        public Guid Id { get; }

        /// <summary>
        /// Identifies the current execution ("run") — a fresh Guid each time the Kobold starts working
        /// (so a resumed/retried task is a distinct run). Keys the per-run telemetry stream (TASK-037).
        /// </summary>
        public Guid RunId { get; private set; }

        /// <summary>
        /// An externally-assigned run id (TASK-040). When set via <see cref="AssignRunId"/> before a
        /// StartWorking* call, the run adopts it instead of minting a fresh Guid — so a transport (e.g. the
        /// /kobold WebSocket endpoint) can subscribe to this run's telemetry <em>before</em> it starts, with
        /// no drop-before-subscribe race. Consumed (cleared) when the run begins.
        /// </summary>
        private Guid? _assignedRunId;

        /// <summary>Offers <c>ask_human</c> to a plan run when Drake wired it; the plan paths remove it with the other plan tools.</summary>
        private void AddAskHumanTool(KoboldPlanService? planService)
        {
            StopAfterToolTurn = false;
            if (OnAskHuman == null || ImplementationPlan == null)
                return;
            Agent.AddTool(new AskHumanTool(
                ImplementationPlan, planService, _logger,
                ProjectId, TaskId?.ToString(), Id,
                OnAskHuman, () => StopAfterToolTurn = true));
        }

        /// <summary>Assigns the run id the next StartWorking* call will adopt (see <see cref="_assignedRunId"/>).</summary>
        public void AssignRunId(Guid runId) => _assignedRunId = runId;

        /// <summary>Returns the assigned run id if one was set (clearing it), otherwise a fresh Guid.</summary>
        private Guid ConsumeAssignedRunId()
        {
            var id = _assignedRunId ?? Guid.NewGuid();
            _assignedRunId = null;
            return id;
        }

        /// <summary>
        /// The agent instance created by KoboldLairAgentFactory
        /// </summary>
        public Agent Agent { get; }

        /// <summary>
        /// Type of agent (e.g., "csharp", "javascript", "react")
        /// </summary>
        public string AgentType { get; }

        /// <summary>
        /// Project identifier this Kobold belongs to
        /// </summary>
        public string? ProjectId { get; private set; }

        /// <summary>
        /// Task identifier this Kobold is assigned to (null if unassigned)
        /// </summary>
        public Guid? TaskId { get; private set; }

        /// <summary>
        /// Task description this Kobold is working on
        /// </summary>
        public string? TaskDescription { get; private set; }

        /// <summary>
        /// Feature ID this task implements (from specification)
        /// </summary>
        public string? FeatureId { get; private set; }

        /// <summary>
        /// Feature name this task implements (from specification)
        /// </summary>
        public string? FeatureName { get; private set; }

        /// <summary>
        /// Feature description this task implements (from specification)
        /// </summary>
        public string? FeatureDescription { get; private set; }

        /// <summary>
        /// Specification context for the task (project requirements, architecture, etc.)
        /// </summary>
        public string? SpecificationContext { get; private set; }

        /// <summary>
        /// Project structure guidelines (naming conventions, directory organization, etc.)
        /// </summary>
        public ProjectStructure? ProjectStructure { get; private set; }

        /// <summary>
        /// Specification version when this Kobold was created
        /// </summary>
        private int _assignedSpecificationVersion = 1;
        private string? _assignedSpecificationHash;

        /// <summary>
        /// The specification's own text inside <see cref="SpecificationContext"/>, which a change replaces, keeping what
        /// Drake put around it (TASK-297)
        /// </summary>
        private string? _assignedSpecificationText;

        /// <summary>
        /// Path to specification file for version checking
        /// </summary>
        private string? _specificationPath;

        /// <summary>
        /// Current status of this Kobold
        /// </summary>
        public KoboldStatus Status { get; private set; }

        /// <summary>
        /// Timestamp when the Kobold was created
        /// </summary>
        public DateTime CreatedAt { get; }

        /// <summary>
        /// Timestamp when the Kobold was assigned to a task
        /// </summary>
        public DateTime? AssignedAt { get; private set; }

        /// <summary>
        /// Timestamp when the Kobold started working
        /// </summary>
        public DateTime? StartedAt { get; private set; }

        /// <summary>
        /// Timestamp of the last successful LLM response
        /// Used for detecting truly stuck agents (no response for extended period)
        /// </summary>
        public DateTime? LastLlmResponseAt { get; private set; }

        /// <summary>
        /// Timestamp when the Kobold completed the task
        /// </summary>
        public DateTime? CompletedAt { get; private set; }

        /// <summary>
        /// Error message if the Kobold encountered an error
        /// </summary>
        public string? ErrorMessage { get; private set; }

        /// <summary>
        /// The provider's classification when the run ended on a failed model call (TASK-129): what decides whether the task
        /// is retried, and how soon. Null for any other ending.
        /// </summary>
        public LlmFailure? Failure { get; private set; }

        /// <summary>
        /// Ends this Kobold's turn before any work, failed with the planner's reason (TASK-284): a planning that gave no
        /// plan fails the task, carrying a failed model call's classification for failure recovery.
        /// </summary>
        public void FailPlanning(string error, LlmFailure? failure)
        {
            ErrorMessage = error;
            Failure = failure;
            Status = KoboldStatus.Failed;
            CompletedAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Implementation plan for this task (optional, for resumability)
        /// </summary>
        public KoboldImplementationPlan? ImplementationPlan { get; internal set; }

        /// <summary>
        /// Short task name from Wyvern analysis (e.g., "Create User model").
        /// Helps the planner focus on the essence of the task.
        /// </summary>
        public string? TaskName { get; private set; }

        /// <summary>
        /// Task priority from Wyvern analysis ("critical", "high", "normal", "low").
        /// Allows the planner to adjust plan granularity based on importance.
        /// </summary>
        public string? TaskPriority { get; private set; }

        /// <summary>
        /// Task complexity from Wyvern analysis ("low", "medium", "high").
        /// Allows the planner to calibrate step count and iteration budget.
        /// </summary>
        public string? TaskComplexity { get; private set; }

        /// <summary>
        /// Structured list of task IDs this task depends on.
        /// Passed to planner as explicit dependency info, not just embedded in description text.
        /// </summary>
        public List<string>? TaskDependencies { get; private set; }

        /// <summary>
        /// Module API signatures extracted during planning, preserved for execution.
        /// Allows the executing Kobold to verify imports match actual module exports.
        /// </summary>
        public Dictionary<string, List<string>>? ModuleApis { get; private set; }

        /// <summary>
        /// Project constraints from Wyrm and Wyvern that must not be violated.
        /// Passed to KoboldPlannerAgent during plan creation for constraint-aware planning.
        /// </summary>
        public List<string>? ProjectConstraints { get; private set; }

        /// <summary>
        /// Callback invoked when an escalation alert is raised during execution.
        /// Drake wires this to route escalations to the appropriate upstream agent.
        /// </summary>
        public Action<EscalationAlert>? OnEscalation { get; set; }

        /// <summary>Set by Drake: parks the task on an <c>ask_human</c> question. Null leaves the tool out (TASK-021).</summary>
        public Func<AskHumanQuestion, CancellationToken, Task<AskHumanOutcome>>? OnAskHuman { get; set; }

        /// <summary>
        /// Set by Drake: the task's answered and timed-out decisions, oldest first (TASK-022). The run hears each one as
        /// a tagged user message; a resumed run skips those its restored conversation already holds.
        /// </summary>
        public IReadOnlyList<HumanAnswer> HumanAnswers { get; set; } = Array.Empty<HumanAnswer>();

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _resolutionNotes = new();
        private int _planRevised;

        /// <summary>
        /// Called by Drake after it revised this Kobold's live plan in place (TASK-026): the run's step tracking follows
        /// the revised plan at its next iteration, and <paramref name="note"/>, when given, is heard before its next model
        /// call. A note queued after the run ended is never sent; the next run hears it from the plan.
        /// </summary>
        internal void PlanRevised(string? note)
        {
            if (!string.IsNullOrEmpty(note))
                _resolutionNotes.Enqueue(note);
            Interlocked.Exchange(ref _planRevised, 1);
        }

        /// <summary>The notes queued for the running conversation and not yet heard.</summary>
        internal IReadOnlyCollection<string> QueuedResolutionNotes => _resolutionNotes.ToArray();

        internal bool TakePlanRevised() => Interlocked.Exchange(ref _planRevised, 0) == 1;

        internal bool TryTakeResolutionNote(out string note) => _resolutionNotes.TryDequeue(out note!);

        /// <summary>
        /// The server's <c>KoboldLair:Reflection</c> settings for this run's <c>reflect</c> tool (TASK-259); Drake sets it.
        /// Null runs on the defaults.
        /// </summary>
        public Configuration.ReflectionConfiguration? ReflectionConfig { get; set; }

        /// <summary>
        /// Reads a task's spend against its budget (project id, task id), for this run's <c>reflect</c> tool and the
        /// monitor (TASK-027); Drake sets it when spend-aware reflection is on. Null leaves both as before.
        /// </summary>
        public Func<string, string, CancellationToken, Task<Services.SpendSnapshot?>>? SpendReader { get; set; }

        /// <summary>
        /// The cross-step coherence check for this run's <c>update_plan_step</c> (TASK-028); Drake sets it when
        /// <c>Planning:CoherenceCheck</c> is on. Null leaves the plan as it is planned.
        /// </summary>
        public Services.IPlanCoherenceCheck? CoherenceCheck { get; set; }

        /// <summary>This run's task's spend, or null when there is no reader or no task (TASK-027).</summary>
        public Func<CancellationToken, Task<Services.SpendSnapshot?>>? SpendLookup() =>
            SpendReader is { } read && !string.IsNullOrEmpty(ProjectId) && TaskId is { } taskId
                ? ct => read(ProjectId, taskId.ToString(), ct)
                : null;

        /// <summary>A question parked the task: stop the run when the next model call would start.</summary>
        internal bool StopAfterToolTurn { get; set; }

        /// <summary>
        /// Set by Drake: whether the task waits on a person. A parallel batch whose sibling asked stops at its own next
        /// turn boundary when this turns true (TASK-171, FEATURE-028 D10).
        /// </summary>
        public Func<bool>? IsTaskParked { get; set; }

        /// <summary>The run stops for a person: this run asked, or the task was parked while it ran.</summary>
        internal bool WaitsOnPerson => StopAfterToolTurn || IsTaskParked?.Invoke() == true;

        /// <summary>
        /// Inject the reflection prompt every this many iterations of one step (0 = never). It was
        /// <c>AgentOptions.CheckpointInterval</c> until Birko TASK-527 removed that option (nothing in Birko read it);
        /// the default 3 is the value it always had here.
        /// </summary>
        public int CheckpointInterval { get; set; } = 3;

        /// <summary>
        /// Creates a new Kobold with an agent instance
        /// </summary>
        public Kobold(Agent agent, string agentType, ILogger<Kobold>? logger = null)
        {
            Id = Guid.NewGuid();
            Agent = agent;
            AgentType = agentType;
            Status = KoboldStatus.Unassigned;
            CreatedAt = DateTime.UtcNow;
            _logger = logger;
            _validationService = new StepValidationService(logger as ILogger<StepValidationService>);

            // No person reads a Kobold's console (TASK-300): Birko's ask_user always answers with an error on the server,
            // and display_text shows nothing to anyone. A plan run asks a person through ask_human instead
            Agent.RemoveTool("ask_user");
            Agent.RemoveTool("display_text");
            
            // Set up LLM response callback to track activity and prevent false timeouts
            Agent.Options.OnLlmResponseReceived = () =>
            {
                LastLlmResponseAt = DateTime.UtcNow;
            };
            
            _logger?.LogInformation("Kobold {KoboldId} created with agent type {AgentType} at {CreatedAt:o}", 
                Id.ToString()[..8], agentType, CreatedAt);
        }

        /// <summary>
        /// Sets the shared planning context service for workspace awareness
        /// </summary>
        public void SetSharedPlanningContext(SharedPlanningContextService? sharedPlanningContext)
        {
            _sharedPlanningContext = sharedPlanningContext;
        }

        /// <summary>
        /// Sets the per-run event source (TASK-037) the tool loop publishes execution telemetry to.
        /// Optional — when null (default, e.g. headless Drake runs with no transport attached) all
        /// publishing short-circuits and execution is unaffected.
        /// </summary>
        public void SetRunEventSource(RunEvents? runEventSource)
        {
            _runEventSource = runEventSource;
        }

        /// <summary>
        /// Publishes a per-run event, stamping the common identity fields. No-op (and zero allocation
        /// of the stamped copy is avoided) when no event source is attached.
        /// </summary>
        private void PublishRunEvent(KoboldRunEvent evt)
        {
            if (_runEventSource == null) return;
            _runEventSource.Publish(evt with
            {
                RunId = RunId,
                KoboldId = Id,
                ProjectId = ProjectId,
                TaskId = TaskId?.ToString(),
                AgentType = AgentType
            });
        }

        /// <summary>
        /// Ends the run's telemetry: a terminal event (completed with the plan's step counts, or an error naming the
        /// status), then completes the stream so subscribers' readers finish. Called from every run path's
        /// <c>finally</c>; a no-op without an event source.
        /// </summary>
        private void EndRunTelemetry()
        {
            if (_runEventSource == null) return;
            if (Status == KoboldStatus.Done)
                PublishRunEvent(new RunCompletedEvent
                {
                    FinalStatus = Status,
                    CompletedSteps = ImplementationPlan?.CompletedStepsCount ?? 0,
                    TotalSteps = ImplementationPlan?.Steps.Count ?? 0
                });
            else
                PublishRunEvent(new RunErrorEvent { Message = ErrorMessage ?? $"Run ended with status {Status}" });
            _runEventSource.CompleteRun(RunId);
        }

        /// <summary>
        /// Sets project constraints for this Kobold (from Wyrm and Wyvern analysis).
        /// These are passed to the KoboldPlannerAgent during plan creation.
        /// </summary>
        public void SetProjectConstraints(List<string>? constraints)
        {
            ProjectConstraints = constraints;
        }

        /// <summary>
        /// Sets task metadata from Wyvern analysis for richer planning context.
        /// Gaps 1-3 fix: passes task name, priority, complexity, and structured dependencies
        /// to the planner so it can adjust plan granularity accordingly.
        /// </summary>
        public void SetTaskMetadata(string? taskName, string? taskPriority, string? taskComplexity, List<string>? taskDependencies)
        {
            TaskName = taskName;
            TaskPriority = taskPriority;
            TaskComplexity = taskComplexity;
            TaskDependencies = taskDependencies;
        }

        /// <summary>
        /// Stores module API signatures for use during execution.
        /// Gap 4 fix: preserves APIs discovered during planning so the executing
        /// Kobold can verify imports match actual module exports.
        /// </summary>
        public void SetModuleApis(Dictionary<string, List<string>>? moduleApis)
        {
            ModuleApis = moduleApis;
        }

        /// <summary>
        /// Assigns this Kobold to a specific task
        /// </summary>
        /// <param name="taskId">Task identifier</param>
        /// <param name="taskDescription">Description of the task to execute</param>
        /// <param name="projectId">Project identifier this task belongs to</param>
        /// <param name="specificationContext">Optional specification context for the task</param>
        /// <param name="projectStructure">Project structure guidelines</param>
        /// <param name="specificationVersion">Specification version when task was created</param>
        /// <param name="specificationPath">Path to specification file for version checking</param>
        /// <param name="specificationText">The specification file's text as read for <paramref name="specificationContext"/></param>
        public void AssignTask(
            Guid taskId,
            string taskDescription,
            string? projectId = null,
            string? specificationContext = null,
            ProjectStructure? projectStructure = null,
            int specificationVersion = 1,
            string? specificationPath = null,
            string? specificationText = null)
        {
            if (Status != KoboldStatus.Unassigned)
            {
                throw new InvalidOperationException($"Cannot assign task to Kobold {Id} - current status is {Status}");
            }

            TaskId = taskId;
            TaskDescription = taskDescription;
            ProjectId = projectId;
            SpecificationContext = specificationContext;
            ProjectStructure = projectStructure;
            _assignedSpecificationVersion = specificationVersion;
            _assignedSpecificationText = specificationText;
            _assignedSpecificationHash = specificationText == null
                ? null
                : DraCode.KoboldLair.Models.Projects.Specification.ComputeHash(specificationText);
            _specificationPath = specificationPath;
            Status = KoboldStatus.Assigned;
            AssignedAt = DateTime.UtcNow;

            // Its model calls record the task they serve, so its spend sums per task (TASK-027)
            if (Agent.Provider is Birko.AI.Resilience.Services.TrackedLlmProvider tracked)
                tracked.TaskId = taskId.ToString();
        }

        /// <summary>
        /// Updates the specification context for this Kobold.
        /// Can be called after plan creation to provide more focused context.
        /// </summary>
        /// <param name="specificationContext">New specification context</param>
        public void UpdateSpecificationContext(string? specificationContext)
        {
            if (Status == KoboldStatus.Working)
            {
                throw new InvalidOperationException($"Cannot update specification context while Kobold {Id} is working");
            }

            SpecificationContext = specificationContext;
        }

        /// <summary>
        /// Updates the feature context for this Kobold.
        /// This information comes from the specification and helps the Kobold understand
        /// which feature it is implementing.
        /// </summary>
        /// <param name="featureId">Feature ID from specification</param>
        /// <param name="featureName">Feature name from specification</param>
        /// <param name="featureDescription">Feature description from specification</param>
        public void UpdateFeatureContext(
            string? featureId,
            string? featureName,
            string? featureDescription)
        {
            if (Status == KoboldStatus.Working)
            {
                throw new InvalidOperationException($"Cannot update feature context while Kobold {Id} is working");
            }

            FeatureId = featureId;
            FeatureName = featureName;
            FeatureDescription = featureDescription;
        }

        /// <summary>

        /// <summary>
        /// Sets the full Specification for this Kobold.
        /// This provides access to all features and acceptance criteria.
        /// </summary>
        public void SetSpecification(Specification specification)
        {
            if (Status == KoboldStatus.Working)
            {
                throw new InvalidOperationException($"Cannot set specification while Kobold {Id} is working");
            }

            _specification = specification;
        }
        /// Phase 4: Sets the indices of steps this Kobold should execute in parallel mode.
        /// When set, the Kobold will only work on the assigned steps instead of all steps.
        /// </summary>
        /// <param name="stepIndices">List of 0-based step indices to execute</param>
        public void SetAssignedStepIndices(List<int> stepIndices)
        {
            // Validate indices are within plan bounds
            if (ImplementationPlan != null)
            {
                var maxIndex = ImplementationPlan.Steps.Count - 1;
                var invalidIndices = stepIndices.Where(i => i < 0 || i > maxIndex).ToList();
                if (invalidIndices.Count > 0)
                {
                    _logger?.LogWarning(
                        "Kobold {KoboldId}: Removing {Count} out-of-bounds step indices (max: {Max}): {Indices}",
                        Id.ToString()[..8], invalidIndices.Count, maxIndex, string.Join(", ", invalidIndices));
                    stepIndices = stepIndices.Where(i => i >= 0 && i <= maxIndex).ToList();
                }
            }

            _assignedStepIndices = stepIndices;

            // Update the plan with this assignment
            if (ImplementationPlan != null)
            {
                ImplementationPlan.AssignSteps(Id.ToString(), stepIndices);
            }

            _logger?.LogDebug(
                "Kobold {KoboldId} assigned {Count} steps for parallel execution: {StepIndices}",
                Id.ToString()[..8], stepIndices.Count, string.Join(", ", stepIndices));
        }

        /// <summary>
        /// Phase 4: Gets the indices of steps assigned to this Kobold.
        /// Returns null if this Kobold should execute all steps (sequential mode).
        /// </summary>
        public List<int>? GetAssignedStepIndices()
        {
            return _assignedStepIndices;
        }

        /// <summary>
        /// Phase 4: Clears any step assignment, reverting to sequential execution of all steps.
        /// </summary>
        public void ClearAssignedStepIndices()
        {
            _assignedStepIndices = null;

            if (ImplementationPlan != null)
            {
                ImplementationPlan.ClearStepAssignments(Id.ToString());
            }

            _logger?.LogDebug("Kobold {KoboldId} step assignment cleared", Id.ToString()[..8]);
        }

        /// <summary>
        /// Phase 4: Filters steps based on assigned step indices.
        /// When _assignedStepIndices is set, returns only the assigned steps.
        /// Otherwise, returns all steps for backward compatibility.
        /// </summary>
        /// <param name="allSteps">All steps in the plan</param>
        /// <returns>Filtered list of steps to display/execute</returns>
        private List<ImplementationStep> FilterAssignedSteps(List<ImplementationStep> allSteps)
        {
            if (_assignedStepIndices == null || _assignedStepIndices.Count == 0)
            {
                // No assignment - return all steps (backward compatible)
                return allSteps;
            }

            // Return only assigned steps
            return _assignedStepIndices
                .Where(i => i >= 0 && i < allSteps.Count)
                .Select(i => allSteps[i])
                .ToList();
        }

        /// <summary>
        /// Checks if specification has changed and reloads if necessary
        /// </summary>
        private async Task EnsureCurrentSpecificationAsync()
        {
            if (string.IsNullOrEmpty(_specificationPath) || !File.Exists(_specificationPath))
            {
                return;
            }

            try
            {
                var currentContent = await File.ReadAllTextAsync(_specificationPath);
                var currentHash = DraCode.KoboldLair.Models.Projects.Specification.ComputeHash(currentContent);

                // Read persisted version from specification.features.json (wrapped format)
                var featuresPath = Path.Combine(Path.GetDirectoryName(_specificationPath) ?? "", "specification.features.json");
                int persistedVersion = _assignedSpecificationVersion;

                if (File.Exists(featuresPath))
                {
                    try
                    {
                        var featuresJson = await File.ReadAllTextAsync(featuresPath);
                        using var doc = System.Text.Json.JsonDocument.Parse(featuresJson);
                        // New format has "specificationVersion" property
                        if (doc.RootElement.TryGetProperty("specificationVersion", out var versionProp))
                        {
                            persistedVersion = versionProp.GetInt32();
                        }
                    }
                    catch { }
                }

                // Nothing recorded at assignment to compare with: the file as it is now is the baseline
                if (_assignedSpecificationHash == null)
                {
                    _assignedSpecificationHash = currentHash;
                    _assignedSpecificationVersion = persistedVersion;
                    return;
                }

                // Detect changes by version number OR content hash (handles downgrades and edits without version bump)
                var contentChanged = !string.Equals(currentHash, _assignedSpecificationHash, StringComparison.OrdinalIgnoreCase);
                var versionChanged = persistedVersion != _assignedSpecificationVersion;

                if (versionChanged || contentChanged)
                {
                    _logger?.LogWarning(
                        "Kobold {KoboldId}: Specification changed (version: {OldVersion} → {NewVersion}, content hash changed: {HashChanged}). Reloading context.",
                        Id.ToString()[..8], _assignedSpecificationVersion, persistedVersion, contentChanged);

                    // Only the specification's own text is replaced: the constraints block and everything else Drake
                    // put around it stay (TASK-297)
                    var context = SpecificationContext ?? "";
                    var at = string.IsNullOrEmpty(_assignedSpecificationText)
                        ? -1
                        : context.IndexOf(_assignedSpecificationText, StringComparison.Ordinal);
                    SpecificationContext = at >= 0
                        ? context[..at] + currentContent + context[(at + _assignedSpecificationText!.Length)..]
                        : context + "\n\n## Project Specification (changed since this task was assigned)\n\n" + currentContent;
                    _assignedSpecificationText = currentContent;
                    _assignedSpecificationVersion = persistedVersion;
                    _assignedSpecificationHash = currentHash;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Kobold {KoboldId}: Failed to check specification version", Id.ToString()[..8]);
            }
        }

        /// <summary>
        /// Starts working on the assigned task and executes it through the underlying agent.
        /// Automatically transitions to Done on success or captures error on failure.
        /// </summary>
        /// <param name="maxIterations">Maximum iterations for agent execution</param>
        /// <returns>Messages from agent execution</returns>
        public async Task<List<Message>> StartWorkingAsync(int maxIterations = 30)
        {
            if (Status != KoboldStatus.Assigned)
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} is not assigned (current status: {Status})");
            }

            if (string.IsNullOrEmpty(TaskDescription))
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} has no task description");
            }

            var workStart = DateTime.UtcNow;
            Status = KoboldStatus.Working;
            StartedAt = workStart;
            LastLlmResponseAt = DateTime.UtcNow; // Initialize to start time
            // A run without a plan has telemetry too (TASK-184): started now, ended in the finally below
            RunId = ConsumeAssignedRunId();
            PublishRunEvent(new RunStartedEvent());

            var taskPreview = TaskDescription?.Length > 60
                ? TaskDescription.Substring(0, 60) + "..."
                : TaskDescription ?? "unknown";

            _logger?.LogInformation("[Kobold] START {KoboldId} | Type: {AgentType} | Task: {TaskPreview}",
                Id.ToString()[..8], AgentType, taskPreview);

            // Check if specification version changed before starting work
            if (!string.IsNullOrEmpty(_specificationPath))
            {
                await EnsureCurrentSpecificationAsync();
            }

            try
            {
                // Build the full task prompt with specification context if available
                var fullTaskPrompt = TaskDescription!;

                // Track LLM call timing
                var llmStart = DateTime.UtcNow;
                
                if (!string.IsNullOrEmpty(SpecificationContext))
                {
                    fullTaskPrompt = $@"# Task Context

You are working on a task that is part of a larger project. Below is the project specification that provides important context for this task.

## Project Specification

{FirstPromptBudget.Specification(SpecificationContext, _assignedSpecificationText)}

---

## Your Task

{TaskDescription}

**Important**: Keep the project specification in mind while completing this task. Ensure your implementation aligns with the overall project requirements and architecture described above.";
                }

                // Execute the task through the underlying agent in non-interactive mode
                var run = await ContinuePastTruncationAsync(
                    await Agent.RunWithOutcomeAsync(fullTaskPrompt, maxIterations), maxIterations, planService: null,
                    CancellationToken.None);
                var messages = run.Conversation;
                Failure = run.Failure;

                var llmDuration = DateTime.UtcNow - llmStart;
                _logger?.LogDebug("[Kobold] LLM call completed in {Duration}ms | {KoboldId}",
                    llmDuration.TotalMilliseconds.ToString("F0"), Id.ToString()[..8]);

                // How the run ended decides, never words in the reply (TASK-282)
                var verdict = RunOutcomePolicy.Decide(run.Outcome, run.Detail, run.StopReason, plan: null, parked: false, messages);
                if (verdict.Kind != RunVerdictKind.Done)
                {
                    var executionError = verdict.Error ?? "The run ended before the model finished.";
                    ErrorMessage = executionError;
                    Status = KoboldStatus.Failed;
                    CompletedAt = DateTime.UtcNow;

                    _logger?.LogWarning(
                        "Kobold {KoboldId} failed with errors\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Error: {ErrorMessage}",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", taskPreview, executionError);
                    return messages;
                }

                // Task completed successfully - transition to Done
                Status = KoboldStatus.Done;
                CompletedAt = DateTime.UtcNow;

                var totalDuration = DateTime.UtcNow - workStart;
                _logger?.LogInformation("[Kobold] COMPLETE {KoboldId} | Type: {AgentType} | Duration: {Duration}ms | Task: {TaskPreview}",
                    Id.ToString()[..8], AgentType, totalDuration.TotalMilliseconds.ToString("F0"), taskPreview);

                return messages;
            }
            catch (Exception ex)
            {
                // Task failed - capture error and transition to Failed
                ErrorMessage = ex.Message;
                Status = KoboldStatus.Failed;
                CompletedAt = DateTime.UtcNow;

                var totalDuration = DateTime.UtcNow - workStart;
                _logger?.LogError(ex,
                    "[Kobold] FAILED {KoboldId} | Type: {AgentType} | Duration: {Duration}ms | Task: {TaskPreview}",
                    Id.ToString()[..8], AgentType, totalDuration.TotalMilliseconds.ToString("F0"), taskPreview);
                throw; // Re-throw so caller knows it failed
            }
            finally
            {
                EndRunTelemetry();
            }
        }

        /// <summary>
        /// Ensures an implementation plan exists for this task.
        /// Loads existing plan from disk or creates a new one using the planner agent.
        /// </summary>
        /// <param name="planService">Service for plan persistence</param>
        /// <param name="planner">Planner agent for creating new plans</param>
        /// <param name="sharedPlanningContext">Optional shared planning context for workspace awareness</param>
        /// <returns>The loaded or created implementation plan</returns>
        public async Task<KoboldImplementationPlan> EnsurePlanAsync(
            KoboldPlanService planService,
            KoboldPlannerAgent planner,
            SharedPlanningContextService? sharedPlanningContext = null)
        {
            if (string.IsNullOrEmpty(ProjectId) || !TaskId.HasValue)
            {
                throw new InvalidOperationException("Cannot ensure plan - Kobold must be assigned to a task first");
            }

            if (string.IsNullOrEmpty(TaskDescription))
            {
                throw new InvalidOperationException("Cannot ensure plan - Kobold has no task description");
            }

            var taskIdStr = TaskId.Value.ToString();

            // Try to load existing plan
            var existing = await planService.LoadPlanAsync(ProjectId, taskIdStr);
            if (existing != null && existing.Status != PlanStatus.Failed)
            {
                ImplementationPlan = existing;
                return existing;
            }
            // A plan replaced (a refined task, TASK-257) hands what the task was told to the new one
            var earlierNotes = existing?.ResolutionNotes ?? new List<ResolutionNote>();

            // Gather workspace state for planning
            List<string>? workspaceFiles = null;
            HashSet<string>? filesInUse = null;
            Dictionary<string, string>? fileMetadata = null;
            List<KoboldImplementationPlan>? relatedPlans = null;
            List<PlanningInsight>? similarTaskInsights = null;
            Dictionary<string, string>? bestPractices = null;

            try
            {
                // Get list of existing files in workspace
                var workspacePath = Agent.Options.WorkingDirectory;
                if (Directory.Exists(workspacePath))
                {
                    workspaceFiles = FirstPromptBudget.ListWorkspace(workspacePath);
                }

                // Get files currently being worked on by other agents
                if (sharedPlanningContext != null && !string.IsNullOrEmpty(ProjectId))
                {
                    filesInUse = await sharedPlanningContext.GetFilesInUseAsync(ProjectId);

                    // Get file metadata with purposes
                    var metadataDict = await sharedPlanningContext.GetFileMetadataAsync(ProjectId);
                    fileMetadata = metadataDict.ToDictionary(
                        kvp => kvp.Key,
                        kvp => string.IsNullOrWhiteSpace(kvp.Value.Purpose)
                            ? $"{kvp.Value.Category} file"
                            : kvp.Value.Purpose
                    );

                    // GAP 1 FIX: Get learning context from SharedPlanningContextService

                    // Get related plans that touched similar files
                    if (workspaceFiles != null && workspaceFiles.Any())
                    {
                        relatedPlans = await sharedPlanningContext.GetRelatedPlansAsync(
                            ProjectId,
                            taskIdStr,
                            workspaceFiles);

                        if (relatedPlans.Any())
                        {
                            _logger?.LogDebug("Found {Count} related plans for task {TaskId}",
                                relatedPlans.Count, taskIdStr[..8]);
                        }
                    }

                    // Get insights from similar task executions (same agent type)
                    similarTaskInsights = await sharedPlanningContext.GetSimilarTaskInsightsAsync(
                        ProjectId,
                        AgentType);

                    if (similarTaskInsights.Any())
                    {
                        _logger?.LogDebug("Found {Count} similar task insights for agent type {AgentType}",
                            similarTaskInsights.Count, AgentType);
                    }

                    // Get best practices learned for this agent type
                    bestPractices = await sharedPlanningContext.GetBestPracticesAsync(AgentType);

                    // Also get cross-project insights if within-project insights are sparse
                    if (similarTaskInsights.Count < 3)
                    {
                        var crossProjectInsights = await sharedPlanningContext.GetCrossProjectInsightsAsync(
                            ProjectId,
                            AgentType);

                        if (crossProjectInsights.Any())
                        {
                            _logger?.LogDebug("Added {Count} cross-project insights for agent type {AgentType}",
                                crossProjectInsights.Count, AgentType);
                            similarTaskInsights.AddRange(crossProjectInsights);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to gather workspace state for planning, proceeding without it");
            }

            // Extract public API signatures from existing workspace files for cross-module awareness
            // Also merge APIs from other feature branches via SharedPlanningContextService
            Dictionary<string, List<string>>? moduleApis = null;
            try
            {
                var workspacePath = Agent.Options.WorkingDirectory;
                if (Directory.Exists(workspacePath))
                {
                    moduleApis = ExtractModuleApis(workspacePath);
                }

                // Merge cross-branch APIs from SharedPlanningContextService
                if (_sharedPlanningContext != null && !string.IsNullOrEmpty(ProjectId))
                {
                    var crossBranchApis = await _sharedPlanningContext.GetAllModuleExportsAsync(ProjectId);
                    if (crossBranchApis.Count > 0)
                    {
                        moduleApis ??= new Dictionary<string, List<string>>();
                        foreach (var (filePath, signatures) in crossBranchApis)
                        {
                            // Don't overwrite local APIs — local workspace has the freshest data
                            if (!moduleApis.ContainsKey(filePath))
                            {
                                moduleApis[filePath] = signatures;
                            }
                        }
                        _logger?.LogDebug(
                            "Merged {Count} cross-branch API files into planning context",
                            crossBranchApis.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Could not extract module APIs for planning, proceeding without");
            }

            // Create new plan using the planner agent with workspace awareness and learning context
            // Note: Specification is loaded from project and passed to planner for full feature context
            // Planned where this run works, its feature worktree included, with its granted paths (TASK-308)
            var plan = await planner.InWorkspace(Agent.Options.WorkingDirectory, Agent.Options.AllowedExternalPaths).CreatePlanAsync(
                ProjectId ?? string.Empty,
                taskIdStr,
                TaskDescription ?? string.Empty,
                specification: _specification,
                FeatureId,
                FeatureName,
                FeatureDescription,
                ProjectStructure,
                workspaceFiles,
                filesInUse,
                fileMetadata,
                relatedPlans,
                similarTaskInsights,
                bestPractices,
                moduleApis: moduleApis,
                projectConstraints: ProjectConstraints,
                taskName: TaskName,
                taskPriority: TaskPriority,
                taskComplexity: TaskComplexity,
                taskDependencies: TaskDependencies);

            // Gap 4 fix: Store module APIs on Kobold for use during execution
            if (moduleApis != null && moduleApis.Count > 0)
            {
                SetModuleApis(moduleApis);
            }

            plan.ResolutionNotes.InsertRange(0, earlierNotes);

            // Save the plan
            await planService.SavePlanAsync(plan);
            ImplementationPlan = plan;

            return plan;
        }

        /// <summary>
        /// Starts working on the assigned task with plan awareness.
        /// If a plan exists, includes the plan in the prompt and tracks progress.
        /// Injects the update_plan_step tool to allow the agent to mark steps as completed.
        /// </summary>
        /// <param name="planService">Service for plan persistence (can be null to skip plan updates)</param>
        /// <param name="maxIterations">Maximum iterations for agent execution</param>
        /// <returns>Messages from agent execution</returns>
        public async Task<List<Message>> StartWorkingWithPlanAsync(
            KoboldPlanService? planService,
            int maxIterations = 30,
            CancellationToken cancellationToken = default)
        {
            // This run's own stop: a question parks the task, and the hook stops this run, never a later one (TASK-021)
            using var runStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancellationToken = runStop.Token;

            if (Status != KoboldStatus.Assigned)
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} is not assigned (current status: {Status})");
            }

            if (string.IsNullOrEmpty(TaskDescription))
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} has no task description");
            }

            Status = KoboldStatus.Working;
            RunId = ConsumeAssignedRunId();
            StartedAt = DateTime.UtcNow;
            LastLlmResponseAt = DateTime.UtcNow; // Initialize to start time
            PublishRunEvent(new RunStartedEvent()); // a run without a plan emits nothing else until it ends

            // Every run path checks the specification before its first model call (TASK-297)
            await EnsureCurrentSpecificationAsync();

            // If we have a plan, inject the update_plan_step tool and register context
            bool toolInjected = false;
            if (ImplementationPlan != null)
            {
                // Plan tools carry this run's context, so parallel Kobolds never share it (TASK-120)
                Agent.AddTool(new UpdatePlanStepTool(
                    ImplementationPlan,
                    planService,
                    _logger,
                    _sharedPlanningContext,
                    ProjectId,
                    TaskId?.ToString(),
                    _runEventSource, RunId, Id, AgentType, CoherenceCheck, OnEscalation));
                toolInjected = true;

                // Inject reflection tool for self-assessment
                Agent.AddTool(new ReflectionTool(
                    ImplementationPlan, planService, _logger,
                    ProjectId, TaskId?.ToString(), Id, AgentType,
                    OnEscalation, ReflectionConfig,
                    _runEventSource, RunId, SpendLookup()));

                AddAskHumanTool(planService);
            }

            try
            {
                // Build the full task prompt with plan context if available
                var fullTaskPrompt = WithHumanAnswers(
                    await BuildFullPromptWithPlanAsync(sharedPlanningContext: _sharedPlanningContext));

                // Update plan status
                if (ImplementationPlan != null)
                {
                    ImplementationPlan.Status = PlanStatus.InProgress;
                    ImplementationPlan.AddLogEntry($"Kobold {Id.ToString()[..8]} started working");
                    if (planService != null && !string.IsNullOrEmpty(ProjectId))
                    {
                        await planService.SavePlanDebouncedAsync(ImplementationPlan);
                    }
                }

                // Calculate step-aware max iterations if we have a plan
                int effectiveMaxIterations = maxIterations;
                if (ImplementationPlan != null && ImplementationPlan.Steps.Count > 0)
                {
                    var totalSteps = ImplementationPlan.Steps.Count;
                    effectiveMaxIterations = PlanIterationBudget(maxIterations, totalSteps, Agent.Options.MaxIterationsPerStep);

                    _logger?.LogDebug(
                        "Kobold {KoboldId} using a plan iteration budget of {TotalBudget} for {TotalSteps} step(s)",
                        Id.ToString()[..8], effectiveMaxIterations, totalSteps);
                }

                // Execute the task through the underlying agent
                List<Message> messages;
                AgentRunResult run;
                var hooks = new RunHooks(this, planService, detectSteps: false) { StopRun = runStop.Cancel };
                Agent.Hooks = hooks;
                try
                {
                    run = await Agent.RunWithOutcomeAsync(fullTaskPrompt, effectiveMaxIterations, cancellationToken);
                    run = await ContinuePastTruncationAsync(run, effectiveMaxIterations, planService, cancellationToken);
                    // Steps left open by a turn that ended without a tool call: asked once to go on (TASK-288, CR-14)
                    if (run.Outcome == AgentRunOutcome.Completed && !WaitsOnPerson
                        && ImplementationPlan != null && OpenStepsNudge(ImplementationPlan) is { } nudge)
                        run = await ContinuePastTruncationAsync(
                            await Agent.ContinueWithOutcomeAsync(run.Conversation, nudge, effectiveMaxIterations, cancellationToken),
                            effectiveMaxIterations, planService, cancellationToken);
                    messages = run.Conversation;
                    Failure = run.Failure;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Shutdown, not a failure: the Kobold stays Working, as the enhanced path leaves it
                    await SaveStateOnShutdownAsync(planService, conversation: null);
                    return hooks.ConsistentConversation();
                }
                finally
                {
                    Agent.Hooks = null;
                }

                // A question asked on the last iteration: parked like any question, never finished (TASK-171, D11)
                if (WaitsOnPerson)
                {
                    await SaveStateOnShutdownAsync(planService, conversation: null);
                    return messages;
                }

                // How the run ended and the plan's steps decide, never words in the reply (TASK-282)
                var verdict = RunOutcomePolicy.Decide(run.Outcome, run.Detail, run.StopReason, ImplementationPlan, parked: false, messages);
                if (verdict.Kind == RunVerdictKind.Failed)
                {
                    var planExecutionError = verdict.Error!;
                    ErrorMessage = planExecutionError;
                    Status = KoboldStatus.Failed;
                    CompletedAt = DateTime.UtcNow;

                    // Update plan status on failure
                    await UpdatePlanStatusAsync(planService, success: false, ErrorMessage);

                    var taskPreview = TaskDescription?.Length > 60
                        ? TaskDescription.Substring(0, 60) + "..."
                        : TaskDescription ?? "unknown";
                    _logger?.LogWarning(
                        "Kobold {KoboldId} failed with errors\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Error: {ErrorMessage}",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", taskPreview, planExecutionError);
                    return messages;
                }

                // Update plan status on completion
                await UpdatePlanStatusAsync(planService, success: true);

                // Perform file validation on incomplete steps (advisory logging only)
                if (ImplementationPlan != null)
                {
                    await ValidateAndLogStepCompletionAsync(ImplementationPlan);
                }

                if (verdict.Kind == RunVerdictKind.Done)
                {
                    // Task completed successfully - transition to Done
                    Status = KoboldStatus.Done;
                    CompletedAt = DateTime.UtcNow;
                    var taskPreview = TaskDescription?.Length > 60 
                        ? TaskDescription.Substring(0, 60) + "..." 
                        : TaskDescription ?? "unknown";
                    _logger?.LogInformation(
                        "✓ Kobold {KoboldId} completed successfully\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Agent Type: {AgentType}",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", 
                        taskPreview, AgentType);
                }
                else
                {
                    // Plan has unfinished steps - keep in Working state for resumption
                    // CompletedAt remains null to indicate work is not finished
                    var taskPreview = TaskDescription?.Length > 60 
                        ? TaskDescription.Substring(0, 60) + "..." 
                        : TaskDescription ?? "unknown";
                    _logger?.LogWarning(
                        "⚠ Kobold {KoboldId} incomplete - keeping in Working state\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Plan Progress: {Completed}/{Total} steps",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown",
                        taskPreview, ImplementationPlan?.CompletedStepsCount ?? 0, ImplementationPlan?.Steps.Count ?? 0);
                }

                return messages;
            }
            catch (Exception ex)
            {
                // Update plan status on failure
                await UpdatePlanStatusAsync(planService, success: false, ex.Message);

                // Task failed - capture error and transition to Failed
                ErrorMessage = ex.Message;
                Status = KoboldStatus.Failed;
                CompletedAt = DateTime.UtcNow;
                
                var taskPreview = TaskDescription?.Length > 60 
                    ? TaskDescription.Substring(0, 60) + "..." 
                    : TaskDescription ?? "unknown";
                _logger?.LogError(ex, 
                    "Kobold {KoboldId} failed with exception\n" +
                    "  Project: {ProjectId}\n" +
                    "  Task ID: {TaskId}\n" +
                    "  Task: {TaskDescription}",
                    Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", taskPreview);
                throw;
            }
            finally
            {
                // Clean up: remove the plan tools
                if (toolInjected)
                {
                    Agent.RemoveTool("update_plan_step");
                    Agent.RemoveTool("reflect");
                    Agent.RemoveTool("ask_human");
                }

                // Per-run telemetry (TASK-037): emit a terminal event, then complete the stream so
                // subscribers' readers finish. Runs even on exception propagation (no-op if no source).
                EndRunTelemetry();
            }
        }

        /// <summary>
        /// Starts working on the assigned task with plan awareness and Phase 2 enhancements.
        /// Includes automatic step completion detection and fallback auto-advancement.
        /// Phase 4: Supports plan modifications if enabled.
        /// </summary>
        /// <param name="planService">Service for plan persistence (can be null to skip plan updates)</param>
        /// <param name="maxIterations">Maximum iterations for agent execution</param>
        /// <param name="allowPlanModifications">Whether to allow agent to suggest plan modifications</param>
        /// <param name="autoApproveModifications">Whether to auto-approve modifications</param>
        /// <returns>Messages from agent execution</returns>
        public async Task<List<Message>> StartWorkingWithPlanEnhancedAsync(
            KoboldPlanService? planService,
            int maxIterations = 30,
            bool allowPlanModifications = false,
            bool autoApproveModifications = false,
            CancellationToken cancellationToken = default)
        {
            if (Status != KoboldStatus.Assigned)
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} is not assigned (current status: {Status})");
            }

            if (string.IsNullOrEmpty(TaskDescription))
            {
                throw new InvalidOperationException($"Cannot start working - Kobold {Id} has no task description");
            }

            // If no plan, fall back to standard execution
            if (ImplementationPlan == null)
            {
                return await StartWorkingWithPlanAsync(planService, maxIterations, cancellationToken);
            }

            Status = KoboldStatus.Working;
            RunId = ConsumeAssignedRunId();
            StartedAt = DateTime.UtcNow;
            PublishRunEvent(new RunStartedEvent());

            // Every run path checks the specification before its first model call (TASK-297)
            await EnsureCurrentSpecificationAsync();

            // A parallel batch's copy of the plan saves by merging its own steps into the stored plan (TASK-171, D10)
            ImplementationPlan.BatchSteps = IsParallelMode() ? _assignedStepIndices!.ToList() : null;

            // Plan tools carry this run's context, so parallel Kobolds never share it (TASK-120)
            Agent.AddTool(new UpdatePlanStepTool(
                ImplementationPlan,
                planService,
                _logger,
                _sharedPlanningContext,
                ProjectId,
                TaskId?.ToString(),
                _runEventSource, RunId, Id, AgentType, CoherenceCheck, OnEscalation));

            // Inject reflection tool for self-assessment
            Agent.AddTool(new ReflectionTool(
                ImplementationPlan, planService, _logger,
                ProjectId, TaskId?.ToString(), Id, AgentType,
                OnEscalation, ReflectionConfig,
                _runEventSource, RunId, SpendLookup()));

            AddAskHumanTool(planService);

            // Phase 4: Add modify_plan tool if enabled
            if (allowPlanModifications)
            {
                Agent.AddTool(new ModifyPlanTool(ImplementationPlan, planService, allowPlanModifications, autoApproveModifications, _logger));
            }

            try
            {
                // Build the full task prompt with plan context
                var fullTaskPrompt = await BuildFullPromptWithPlanAsync(sharedPlanningContext: _sharedPlanningContext);

                // Update plan status
                ImplementationPlan.Status = PlanStatus.InProgress;
                ImplementationPlan.AddLogEntry($"Kobold {Id.ToString()[..8]} started working (enhanced mode)");
                if (planService != null && !string.IsNullOrEmpty(ProjectId))
                {
                    await planService.SavePlanDebouncedAsync(ImplementationPlan);
                }

                // Calculate step-aware max iterations
                var totalSteps = ImplementationPlan.Steps.Count;
                var effectiveMaxIterations = PlanIterationBudget(maxIterations, totalSteps, Agent.Options.MaxIterationsPerStep);

                _logger?.LogDebug(
                    "Kobold {KoboldId} using enhanced execution with a plan iteration budget of {TotalBudget} for {TotalSteps} step(s)",
                    Id.ToString()[..8], effectiveMaxIterations, totalSteps);

                var (messages, run) = await RunPlanStepsAsync(fullTaskPrompt, effectiveMaxIterations, planService, cancellationToken);

                // Stopped for a person: the plan and the conversation are saved, and the run is neither finished nor
                // failed, whatever its last turn did to the plan (TASK-171, D10, D11)
                if (WaitsOnPerson)
                {
                    _logger?.LogInformation(
                        "Kobold {KoboldId} stopped: its task waits on a person ({Completed}/{Total} steps done)",
                        Id.ToString()[..8], ImplementationPlan.CompletedStepsCount, ImplementationPlan.Steps.Count);
                    if (planService != null && !string.IsNullOrEmpty(ProjectId))
                        await planService.FlushPlanAsync(ProjectId, ImplementationPlan.TaskId);
                    return messages;
                }

                // How the run ended and the plan's steps decide, never words in the reply (TASK-282); a cancelled run
                // brings no outcome, and its plan decides
                var verdict = RunOutcomePolicy.Decide(run?.Outcome, run?.Detail, run?.StopReason, ImplementationPlan, parked: false, messages);
                if (verdict.Kind == RunVerdictKind.Failed)
                {
                    var enhancedExecutionError = verdict.Error!;
                    ErrorMessage = enhancedExecutionError;
                    Status = KoboldStatus.Failed;
                    CompletedAt = DateTime.UtcNow;

                    // Update plan status on failure
                    await UpdatePlanStatusAsync(planService, success: false, ErrorMessage);

                    var taskPreview = TaskDescription?.Length > 60
                        ? TaskDescription.Substring(0, 60) + "..."
                        : TaskDescription ?? "unknown";
                    _logger?.LogWarning(
                        "Kobold {KoboldId} failed with errors\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Error: {ErrorMessage}",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", taskPreview, enhancedExecutionError);
                    return messages;
                }

                // Update plan status on completion
                await UpdatePlanStatusAsync(planService, success: true);

                // Perform file validation on incomplete steps (advisory logging only)
                await ValidateAndLogStepCompletionAsync(ImplementationPlan);

                if (verdict.Kind == RunVerdictKind.Done)
                {
                    // Task completed successfully - transition to Done
                    Status = KoboldStatus.Done;
                    CompletedAt = DateTime.UtcNow;
                    var taskPreview = TaskDescription?.Length > 60
                        ? TaskDescription.Substring(0, 60) + "..."
                        : TaskDescription ?? "unknown";
                    _logger?.LogInformation(
                        "✓ Kobold {KoboldId} completed successfully\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Agent Type: {AgentType}",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown",
                        taskPreview, AgentType);
                }
                else
                {
                    // Plan has unfinished steps - keep in Working state for resumption
                    var taskPreview = TaskDescription?.Length > 60
                        ? TaskDescription.Substring(0, 60) + "..."
                        : TaskDescription ?? "unknown";
                    _logger?.LogWarning(
                        "⚠ Kobold {KoboldId} incomplete - keeping in Working state\n" +
                        "  Project: {ProjectId}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {TaskDescription}\n" +
                        "  Plan Progress: {Completed}/{Total} steps",
                        Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown",
                        taskPreview, ImplementationPlan.CompletedStepsCount, ImplementationPlan.Steps.Count);
                }

                return messages;
            }
            catch (Exception ex)
            {
                // Update plan status on failure
                await UpdatePlanStatusAsync(planService, success: false, ex.Message);

                // Task failed - capture error and transition to Failed
                ErrorMessage = ex.Message;
                Status = KoboldStatus.Failed;
                CompletedAt = DateTime.UtcNow;

                var taskPreview = TaskDescription?.Length > 60
                    ? TaskDescription.Substring(0, 60) + "..."
                    : TaskDescription ?? "unknown";
                _logger?.LogError(ex,
                    "Kobold {KoboldId} failed with exception\n" +
                    "  Project: {ProjectId}\n" +
                    "  Task ID: {TaskId}\n" +
                    "  Task: {TaskDescription}",
                    Id.ToString()[..8], ProjectId ?? "unknown", TaskId?.ToString()[..8] ?? "unknown", taskPreview);
                throw;
            }
            finally
            {
                // Clean up: remove the plan tools
                Agent.RemoveTool("update_plan_step");
                Agent.RemoveTool("reflect");
                Agent.RemoveTool("ask_human");

                // Phase 4: Clean up modify_plan tool if it was added
                if (allowPlanModifications)
                {
                    Agent.RemoveTool("modify_plan");
                }

                // Per-run telemetry (TASK-037): terminal event + complete the stream (see basic path).
                EndRunTelemetry();
            }
        }

        /// <summary>
        /// Runs the plan through Birko's <see cref="Agent"/> with <see cref="RunHooks"/> doing the step detection
        /// (TASK-125). Resumes from a saved conversation checkpoint when the plan is past its first step. On cancellation
        /// the plan and a resumable checkpoint are saved and the conversation so far is returned, leaving the Kobold Working.
        /// </summary>
        private async Task<(List<Message> Conversation, AgentRunResult? Run)> RunPlanStepsAsync(
            string initialPrompt,
            int maxIterations,
            KoboldPlanService? planService,
            CancellationToken cancellationToken)
        {
            var plan = ImplementationPlan ?? throw new InvalidOperationException("RunPlanStepsAsync requires a plan");

            // This run's own stop: a question parks the task, and the hook stops this run, never a later one (TASK-021)
            using var runStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancellationToken = runStop.Token;

            var hooks = new RunHooks(this, planService, detectSteps: true) { StopRun = runStop.Cancel };
            // A position just past the last step is a finished plan, resumed to hear an answer: it is never restarted (D11)
            if (hooks.CurrentStepIndex > plan.Steps.Count)
            {
                _logger?.LogWarning(
                    "Kobold {KoboldId}: Resume step index {StepIndex} exceeds plan size {PlanSize}. Resetting to step 0.",
                    Id.ToString()[..8], hooks.CurrentStepIndex, plan.Steps.Count);
                hooks.CurrentStepIndex = 0;
            }

            // A plan with work left never resumes past it (TASK-267): a saved position past the last step, or on a finished
            // step, starts at the first unfinished one, where a reopen's revision put its new steps
            var firstOpen = plan.Steps.FindIndex(s => s.Status is StepStatus.Pending or StepStatus.InProgress);
            if (firstOpen >= 0 && (hooks.CurrentStepIndex >= plan.Steps.Count
                                   || plan.Steps[hooks.CurrentStepIndex].Status is StepStatus.Completed or StepStatus.Skipped or StepStatus.Failed))
            {
                hooks.CurrentStepIndex = firstOpen;
                plan.CurrentStepIndex = firstOpen;
            }

            var resumeStepIndex = hooks.CurrentStepIndex;
            var checkpoint = await LoadResumableCheckpointAsync(planService);
            hooks.StartCurrentStep();

            Agent.Hooks = hooks;
            AgentRunResult result;
            try
            {
                if (checkpoint != null)
                {
                    var restored = KoboldPlanService.RestoreConversation(checkpoint);
                    var undelivered = HumanAnswers.Where(a => !HoldsAnswer(restored, a)).ToList();
                    var unheardNotes = plan.ResolutionNotes
                        .Where(n => !HoldsTag(restored, EscalationResolutionNote.TagFor(n.EscalationId))).ToList();
                    var continueFrom = resumeStepIndex >= plan.Steps.Count
                        ? $"Every step of the plan is done. If the answer changes anything you did, change it; then finish. Do NOT redo completed steps."
                        : $"Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}. Do NOT redo already-completed steps.";
                    var resumeMessage = undelivered.Count > 0
                        ? HumanAnswer.Compose(undelivered) + "\n\n" +
                          "Your task was paused for a person's decision. " + continueFrom
                        : unheardNotes.Count > 0 && resumeStepIndex < plan.Steps.Count
                            // A revision, not a restart (TASK-267): the note above says what changed
                            ? $"Your plan was revised (see above). Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}: " +
                              $"{plan.Steps[resumeStepIndex].Title}. Do NOT redo already-completed steps."
                            : $"You were previously working on this task and completed steps up to step {checkpoint.StepIndex + 1}. " +
                              $"The server was restarted. Continue from step {resumeStepIndex + 1} of {plan.Steps.Count}. " +
                              "Do NOT redo already-completed steps.";
                    if (unheardNotes.Count > 0)
                        resumeMessage = EscalationResolutionNote.Compose(unheardNotes) + "\n\n" + resumeMessage;
                    if (SpecificationChangeNote(restored) is { } specificationNote)
                        resumeMessage = specificationNote + "\n\n" + resumeMessage;
                    _logger?.LogInformation(
                        "Kobold {KoboldId} resumed with conversation checkpoint ({MessageCount} messages, step {StepIndex}, {Answers} new answer(s))",
                        Id.ToString()[..8], checkpoint.MessageCount, checkpoint.StepIndex, undelivered.Count);
                    result = await Agent.ContinueWithOutcomeAsync(restored, resumeMessage, maxIterations, cancellationToken);
                }
                else
                {
                    result = await Agent.RunWithOutcomeAsync(WithHumanAnswers(initialPrompt), maxIterations, cancellationToken);
                }
                result = await ContinuePastTruncationAsync(result, maxIterations, planService, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var conversation = hooks.ConsistentConversation();
                await SaveStateOnShutdownAsync(planService, conversation);
                return (conversation, null);
            }
            finally
            {
                Agent.Hooks = null;
            }

            // Steps left open by a turn that ended without a tool call (a text-only or empty reply): the model is asked
            // once to go on before the run ends unfinished and is rerun (TASK-288, CR-14)
            if (result.Outcome == AgentRunOutcome.Completed && !WaitsOnPerson && OpenStepsNudge(plan) is { } nudge)
            {
                Agent.Hooks = hooks;
                try
                {
                    result = await ContinuePastTruncationAsync(
                        await Agent.ContinueWithOutcomeAsync(result.Conversation, nudge, maxIterations, cancellationToken),
                        maxIterations, planService, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    var conversation = hooks.ConsistentConversation();
                    await SaveStateOnShutdownAsync(planService, conversation);
                    return (conversation, null);
                }
                finally
                {
                    Agent.Hooks = null;
                }
            }

            Failure = result.Failure;
            if (result.Outcome == AgentRunOutcome.MaxIterationsReached)
                await hooks.CompleteAsync(result.Conversation);

            // A question asked on the run's last iteration reached no turn boundary: save as the stop would (D11)
            if (WaitsOnPerson)
            {
                await SaveStateOnShutdownAsync(planService, result.Conversation);
                return (result.Conversation, result);
            }

            // A resumed run that failed before finishing a step was most likely failed BY the checkpoint (e.g. a message
            // format the provider rejects): delete it so the next retry starts the step fresh.
            if (result.Outcome is AgentRunOutcome.LlmFailed or AgentRunOutcome.NotConfigured
                && checkpoint != null && hooks.CurrentStepIndex == resumeStepIndex
                && planService != null && !string.IsNullOrEmpty(ProjectId) && TaskId.HasValue)
            {
                _logger?.LogWarning(
                    "Deleting stale conversation checkpoint for Kobold {KoboldId} - LLM error on resume with no progress (step {StepIndex})",
                    Id.ToString()[..8], resumeStepIndex + 1);
                await planService.DeleteConversationCheckpointAsync(ProjectId, TaskId.Value.ToString());
            }

            return (result.Conversation, result);
        }

        /// <summary>
        /// The turns a plan run may take (TASK-302): the configured maximum (<c>Iterations:MaxKoboldIterations</c>), or
        /// <paramref name="perStep"/> turns a step (<c>Planning:IterationsPerStep</c>, its <c>reflect</c> and
        /// <c>update_plan_step</c> turns included) when the plan is longer than that covers. It was
        /// <c>min(max / steps + 2, perStep) × steps</c>, so a one-step plan had 10 turns and a two-step plan 20 whatever
        /// the configured maximum, and hard short steps ran out.
        /// </summary>
        internal static int PlanIterationBudget(int maxIterations, int steps, int perStep) =>
            steps <= 0 ? maxIterations : Math.Max(maxIterations, steps * Math.Max(1, perStep));

        /// <summary>
        /// What a run resumed from its conversation is told when the specification changed since that conversation was
        /// saved (TASK-320): the restored conversation carries the text it was first given, and a resume used to say
        /// nothing, so the task carried on against the old one. A run's own check (<see cref="EnsureCurrentSpecificationAsync"/>)
        /// finds no change, as it is assigned the current text. The specification changed when no user message of the
        /// conversation holds the text this run was given; a later resume that was told already holds it. Null then, and
        /// when that text is not inside <see cref="SpecificationContext"/> as it is (nothing to compare).
        /// </summary>
        internal string? SpecificationChangeNote(IReadOnlyList<Message> restored)
        {
            var text = _assignedSpecificationText;
            if (string.IsNullOrWhiteSpace(text) || SpecificationContext?.Contains(text, StringComparison.Ordinal) != true)
                return null;
            // A first prompt over its budget carried the specification cut, with its fingerprint (TASK-296)
            var marker = FirstPromptBudget.Marker(text);
            if (restored.Any(m => m.Role == "user" && m.GetText() is var said &&
                                  (said.Contains(text, StringComparison.Ordinal) || said.Contains(marker, StringComparison.Ordinal))))
                return null;

            _logger?.LogInformation("Kobold {KoboldId}: the specification changed while the task was stopped; resuming with the current one",
                Id.ToString()[..8]);
            return "# The project specification changed while this task was stopped\n\n" +
                   "What you read earlier in this conversation is an older version. Work from this one from now on: where " +
                   "they differ, this one wins.\n\n" + FirstPromptBudget.Specification(SpecificationContext!, text);
        }

        /// <summary>
        /// What a run whose reply was cut off at the model's output limit is told (TASK-295, CR-26).
        /// </summary>
        internal const string TruncationNotice =
            "Your last reply was cut off at the output limit, so the tool call in it was not run and nothing in it was " +
            "written. Write a large file in parts: write_file with the first part, then append_to_file for each further " +
            "part, each call well under the limit. Then go on with the task.";

        /// <summary>
        /// A reply cut off at the output limit used to end the run (TASK-295, CR-26): the cut write was lost and the rerun
        /// tried the same write. The run goes on with <see cref="TruncationNotice"/>. A second cut with no plan step
        /// finished since the first ends the run as it is: with a plan it raises NeedsSplit, the step being more than one
        /// reply holds; without one there is no step to split, and the cut run fails (TASK-282).
        /// </summary>
        private async Task<AgentRunResult> ContinuePastTruncationAsync(
            AgentRunResult run, int maxIterations, KoboldPlanService? planService, CancellationToken cancellationToken)
        {
            int? finishedAtLastCut = null;
            while (run.Outcome == AgentRunOutcome.Truncated && !WaitsOnPerson)
            {
                var finished = ImplementationPlan?.Steps.Count(s => s.Status is not (StepStatus.Pending or StepStatus.InProgress)) ?? 0;
                if (finishedAtLastCut == finished)
                {
                    if (ImplementationPlan != null)
                        await RaiseRepeatedTruncationAsync(planService);
                    return run;
                }
                finishedAtLastCut = finished;
                _logger?.LogWarning("Kobold {KoboldId}: reply cut off at the output limit; asking for the write in parts",
                    Id.ToString()[..8]);
                run = await Agent.ContinueWithOutcomeAsync(
                    WithoutCutToolCalls(run.Conversation), TruncationNotice, maxIterations, cancellationToken);
            }
            return run;
        }

        /// <summary>
        /// The conversation with the cut turn's tool calls dropped: a provider may keep a cut call (Claude's non-streaming
        /// parse does), and a tool call with no result is a request the next call is refused for. The turn keeps a text.
        /// </summary>
        internal static List<Message> WithoutCutToolCalls(List<Message> conversation)
        {
            if (conversation.Count == 0 || conversation[^1] is not { Role: "assistant" } last
                || last.Content is string text && !string.IsNullOrWhiteSpace(text))
                return conversation;
            var kept = (last.Content as IEnumerable<ContentBlock> ?? [])
                .Where(b => b.Type != "tool_use" && !(b.Type == "text" && string.IsNullOrWhiteSpace(b.Text))).ToList();
            if (kept.Count == 0)
                kept.Add(new ContentBlock { Type = "text", Text = "[reply cut off at the output limit]" });
            return [.. conversation.Take(conversation.Count - 1), new Message { Role = "assistant", Content = kept }];
        }

        /// <summary>
        /// Two cuts in a row on one step: the step asks for more output than one reply holds, so it goes to Drake as
        /// NeedsSplit. Recorded on the plan and saved before Drake hears it, as <c>reflect</c> does.
        /// </summary>
        private async Task RaiseRepeatedTruncationAsync(KoboldPlanService? planService)
        {
            var plan = ImplementationPlan!;
            var alert = new EscalationAlert
            {
                ProjectId = ProjectId ?? plan.ProjectId ?? "",
                TaskId = TaskId?.ToString() ?? plan.TaskId,
                WorkerId = Id.ToString(),
                AgentType = AgentType,
                Source = EscalationSource.ReflectionTool,
                Type = EscalationType.NeedsSplit,
                Summary = "The model's reply was cut off at its output limit twice in a row with no step finished between: " +
                          "the work asks for more output than one reply holds. Split it into smaller parts.",
                ReflectionHistory = plan.Reflections.TakeLast(5).ToList()
            };
            _logger?.LogWarning("Kobold {KoboldId}: reply cut off twice with no progress; escalating NeedsSplit", Id.ToString()[..8]);
            plan.Escalations.Add(alert);
            if (planService != null && !string.IsNullOrEmpty(ProjectId))
                await planService.SavePlanAsync(plan);
            try
            {
                OnEscalation?.Invoke(alert);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error invoking the escalation callback after repeated truncation");
            }
        }

        /// <summary>
        /// What a run whose model ended its turn with steps still open is told, once (TASK-288, CR-14): which steps are
        /// open, and to call a tool. Null when no step is open or one failed (the run's verdict settles those). A parallel
        /// batch reads only its own steps (TASK-325): its copy holds its siblings' as Pending, and a batch whose steps were
        /// done was sent to work on a sibling's, beside the Kobold doing it.
        /// </summary>
        internal static string? OpenStepsNudge(ImplementationPlan plan)
        {
            IReadOnlyList<ImplementationStep> mine = plan is KoboldImplementationPlan { BatchSteps: { Count: > 0 } batch }
                ? batch.Where(i => i >= 0 && i < plan.Steps.Count).Select(i => plan.Steps[i]).ToList()
                : plan.Steps;
            if (mine.Any(s => s.Status == StepStatus.Failed || RunOutcomePolicy.SkippedForAFailure(s)))
                return null;
            var open = mine.Where(s => s.Status is StepStatus.Pending or StepStatus.InProgress).ToList();
            if (open.Count == 0)
                return null;
            var which = open.Count == 1
                ? $"Step {open[0].Index} ({open[0].Title}) is"
                : $"Steps {open[0].Index}..{open[^1].Index} are";
            return $"{which} still open, but your turn ended without a tool call. Call a tool to work on step " +
                   $"{open[0].Index} now, and mark each step with update_plan_step when it is done.";
        }

        /// <summary>
        /// A fresh prompt has no memory: every answer the task has had goes in ahead of it (TASK-022).
        /// </summary>
        private string WithHumanAnswers(string prompt) => WithAnswersOnly(WithResolutionNotes(prompt));

        /// <summary>Every escalation Drake resolved by revising the plan, ahead of a fresh prompt (TASK-026).</summary>
        private string WithResolutionNotes(string prompt)
        {
            var notes = ImplementationPlan?.ResolutionNotes;
            return notes is not { Count: > 0 }
                ? prompt
                : $"# Escalations resolved for this task\n\n{EscalationResolutionNote.Compose(notes)}\n\n{prompt}";
        }

        private string WithAnswersOnly(string prompt) => HumanAnswers.Count == 0
            ? prompt
            : (HumanAnswers.Any(a => a.FromTask != null)
                  ? "# Decisions made by a person for this task and the tasks it depends on"
                  : "# Decisions made by a person for this task") +
              $"\n\n{HumanAnswer.Compose(HumanAnswers)}\n\n{prompt}";

        /// <summary>Whether a user text message of <paramref name="conversation"/> already carries the answer's tag.</summary>
        private static bool HoldsAnswer(List<Message> conversation, HumanAnswer answer) => HoldsTag(conversation, answer.Tag);

        private static bool HoldsTag(List<Message> conversation, string tag) =>
            conversation.Any(m => m.Role == "user" && UserText(m.Content)?.Contains(tag, StringComparison.Ordinal) == true);

        private static string? UserText(object? content) => content switch
        {
            string text => text,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } json => json.GetString(),
            _ => null
        };

        /// <summary>
        /// The saved conversation to resume from, when one fits the plan and the plan is past its first step — or a
        /// person's answer is waiting, since a question asked on the first step must resume the turn that asked it.
        /// </summary>
        private async Task<TaskConversationCheckpoint?> LoadResumableCheckpointAsync(KoboldPlanService? planService)
        {
            var plan = ImplementationPlan!;
            // An answer passed on from a task this one depends on resumes nothing: this task never asked (TASK-175)
            if ((plan.CurrentStepIndex == 0 && !HumanAnswers.Any(a => a.FromTask == null)) || planService == null || string.IsNullOrEmpty(ProjectId) || !TaskId.HasValue)
                return null;

            var checkpoint = await planService.LoadConversationCheckpointAsync(ProjectId, TaskId.Value.ToString());
            if (checkpoint == null)
                return null;

            // A parallel batch's conversation is resumed only by a batch working the same steps (TASK-171, D10)
            if (!(checkpoint.BatchSteps ?? []).SequenceEqual(plan.BatchSteps ?? []))
                return null;

            // Just past the last step is a finished plan whose last turn asked a person (D11)
            if (checkpoint.StepIndex <= plan.Steps.Count)
                return checkpoint;

            _logger?.LogWarning(
                "Kobold {KoboldId}: Checkpoint step index {CheckpointStep} exceeds plan size {PlanSize}. Discarding stale checkpoint.",
                Id.ToString()[..8], checkpoint.StepIndex, plan.Steps.Count);
            await planService.DeleteConversationCheckpointAsync(ProjectId, TaskId.Value.ToString());
            return null;
        }

        /// <summary>
        /// Saves what a stopped run needs to resume: the plan, and the conversation checkpoint when one is given. A
        /// parallel batch saves the conversation only when it asked, as the task has one checkpoint (TASK-171, D10).
        /// </summary>
        private async Task SaveStateOnShutdownAsync(KoboldPlanService? planService, List<Message>? conversation)
        {
            var plan = ImplementationPlan;
            var forPerson = WaitsOnPerson;
            _logger?.LogInformation(
                forPerson
                    ? "Kobold {KoboldId} stopped for a person's decision at step {StepIndex}/{TotalSteps}"
                    : "Graceful shutdown requested for Kobold {KoboldId} at step {StepIndex}/{TotalSteps}",
                Id.ToString()[..8], (plan?.CurrentStepIndex ?? 0) + 1, plan?.Steps.Count ?? 0);

            if (plan == null || planService == null || string.IsNullOrEmpty(ProjectId))
                return;

            plan.AddLogEntry(forPerson
                ? $"Stopped for a person's decision at step {plan.CurrentStepIndex + 1}"
                : $"Graceful shutdown at step {plan.CurrentStepIndex + 1}");
            await planService.SavePlanDebouncedAsync(plan);
            if (conversation != null && (plan.BatchSteps == null || StopAfterToolTurn))
                await planService.SaveConversationCheckpointAsync(plan, conversation);
        }

        /// <summary>
        /// Builds the full task prompt including plan context if available.
        /// Phase 3: Supports progressive detail reveal to reduce token usage.
        /// Phase 4: Filters steps based on assigned step indices for parallel execution.
        /// </summary>
        /// <param name="useProgressiveReveal">Whether to use progressive detail reveal (default: true)</param>
        /// <param name="mediumDetailCount">Number of upcoming steps to show medium details for (default: 2)</param>
        /// <param name="sharedPlanningContext">Optional shared planning context for workspace awareness</param>
        private async Task<string> BuildFullPromptWithPlanAsync(
            bool useProgressiveReveal = true,
            int mediumDetailCount = 2,
            SharedPlanningContextService? sharedPlanningContext = null)
        {
            var sb = new System.Text.StringBuilder();

            // Phase 4: Filter steps based on assigned step indices
            var stepsToDisplay = FilterAssignedSteps(ImplementationPlan?.Steps ?? new List<ImplementationStep>());

            sb.AppendLine("# Task Context");
            sb.AppendLine();
            sb.AppendLine("You are working on a task that is part of a larger project.");
            sb.AppendLine();

            // Add mandatory execution rules
            AppendExecutionRules(sb);

            // Add integration task protocol if this task has many dependencies
            AppendIntegrationProtocol(sb);

            // Add file location guidelines - CRITICAL for correct file placement
            AppendFileLocationGuidelines(sb);

            // Add workspace state section - CRITICAL for execution context
            await AppendWorkspaceStateAsync(sb, sharedPlanningContext);

            // Add execution insights from similar tasks - helps avoid repeating mistakes
            await AppendExecutionInsightsAsync(sb, sharedPlanningContext);

            // Gap 4 fix: Include module API signatures so executing Kobold can verify imports
            if (ModuleApis != null && ModuleApis.Count > 0)
            {
                sb.AppendLine("## Module APIs (for import verification)");
                sb.AppendLine();
                sb.AppendLine("These are the PUBLIC APIs of existing modules. When importing or using these modules,");
                sb.AppendLine("you MUST use their ACTUAL signatures below. Do NOT assume or guess function signatures.");
                sb.AppendLine();

                foreach (var module in ModuleApis.OrderBy(m => m.Key))
                {
                    sb.AppendLine($"### `{module.Key}`");
                    sb.AppendLine("```");
                    foreach (var sig in module.Value)
                    {
                        sb.AppendLine(sig);
                    }
                    sb.AppendLine("```");
                    sb.AppendLine();
                }

                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Add specification context if available
            if (!string.IsNullOrEmpty(SpecificationContext))
            {
                sb.AppendLine("## Project Specification");
                sb.AppendLine();
                sb.AppendLine(FirstPromptBudget.Specification(SpecificationContext, _assignedSpecificationText));
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Add plan context if available
            if (ImplementationPlan != null && ImplementationPlan.Steps.Count > 0)
            {
                // Phase 4: Check if this is parallel execution mode (assigned steps subset)
                bool isParallelMode = _assignedStepIndices != null && _assignedStepIndices.Count > 0
                    && _assignedStepIndices.Count < ImplementationPlan.Steps.Count;

                if (isParallelMode)
                {
                    // Parallel execution mode - show only assigned steps
                    sb.AppendLine("## Implementation Plan (Parallel Execution Mode)");
                    sb.AppendLine();
                    sb.AppendLine($"You are executing a SUBSET of steps from a larger implementation plan.");
                    sb.AppendLine($"Your assigned steps: {_assignedStepIndices!.Count} out of {ImplementationPlan.Steps.Count} total steps.");
                    sb.AppendLine();
                    sb.AppendLine("**CRITICAL**: After completing each step, you MUST call the `update_plan_step` tool to mark it as completed.");
                    sb.AppendLine("This saves your progress and allows the task to be resumed if interrupted.");
                    sb.AppendLine();

                    // Self-Reflection Protocol (parallel mode)
                    sb.AppendLine("## SELF-REFLECTION PROTOCOL");
                    sb.AppendLine();
                    sb.AppendLine("You MUST call the `reflect` tool every 3 iterations to report your status. This is mandatory.");
                    sb.AppendLine("The reflect tool captures your assessment and can trigger escalation if you're stuck.");
                    sb.AppendLine();

                    // Show only assigned steps in summary
                    sb.AppendLine("**Your Assigned Steps:**");
                    foreach (var step in stepsToDisplay)
                    {
                        var statusIcon = step.Status switch
                        {
                            StepStatus.Completed => "[x]",
                            StepStatus.InProgress => "[>]",
                            StepStatus.Failed => "[!]",
                            StepStatus.Skipped => "[-]",
                            _ => "[ ]"
                        };
                        sb.AppendLine($"{statusIcon} Step {step.Index}: {step.Title}");
                    }
                    sb.AppendLine();
                }
                else
                {
                    // Sequential mode - show full plan
                    sb.AppendLine("## Implementation Plan");
                    sb.AppendLine();
                    sb.AppendLine("You have an implementation plan to follow. Execute each step in order.");
                    sb.AppendLine();
                    sb.AppendLine("**CRITICAL**: After completing each step, you MUST call the `update_plan_step` tool to mark it as completed.");
                    sb.AppendLine("This saves your progress and allows the task to be resumed if interrupted.");
                    sb.AppendLine();

                    // Self-Reflection Protocol (tool-based)
                    sb.AppendLine("## SELF-REFLECTION PROTOCOL");
                    sb.AppendLine();
                    sb.AppendLine("You MUST call the `reflect` tool every 3 iterations to report your status. This is mandatory.");
                    sb.AppendLine("The reflect tool captures your assessment and can trigger escalation if you're stuck.");
                    sb.AppendLine();
                    sb.AppendLine("When prompted for reflection, call `reflect` with:");
                    sb.AppendLine("- `progress_percent`: 0-100 estimate of step completion");
                    sb.AppendLine("- `confidence_percent`: 0-100 confidence this approach will succeed");
                    sb.AppendLine("- `decision`: \"continue\", \"pivot\" (change approach), or \"escalate\" (need upstream help)");
                    sb.AppendLine("- `blockers`: any obstacles (optional)");
                    sb.AppendLine("- `escalation_type`: if escalating - \"task_infeasible\", \"missing_dependency\", \"needs_split\", \"wrong_approach\", \"wrong_agent_type\"");
                    sb.AppendLine();
                    sb.AppendLine("## ERROR HANDLING PROTOCOL");
                    sb.AppendLine();
                    sb.AppendLine("When encountering errors, output an ERROR ANALYSIS block:");
                    sb.AppendLine();
                    sb.AppendLine("```");
                    sb.AppendLine("ERROR ANALYSIS:");
                    sb.AppendLine("- What happened: [specific error]");
                    sb.AppendLine("- Root cause: [code issue|external service|config|missing dependency]");
                    sb.AppendLine("- Strategy adjustment: [what to change before retry]");
                    sb.AppendLine("```");
                    sb.AppendLine();
                    sb.AppendLine("**CRITICAL**: After completing each step, call `update_plan_step` immediately.");
                    sb.AppendLine("Before marking complete, verify:");
                    sb.AppendLine("1. Did I create/modify the files specified?");
                    sb.AppendLine("2. Does the code actually work (no obvious errors)?");
                    sb.AppendLine("3. Is the step truly complete?");
                    sb.AppendLine();

                    // Show plan summary
                    foreach (var step in ImplementationPlan.Steps)
                    {
                        var statusIcon = step.Status switch
                        {
                            StepStatus.Completed => "[x]",
                            StepStatus.InProgress => "[>]",
                            StepStatus.Failed => "[!]",
                            StepStatus.Skipped => "[-]",
                            _ => "[ ]"
                        };
                        sb.AppendLine($"{statusIcon} Step {step.Index}: {step.Title}");
                    }
                    sb.AppendLine();

                    // Show current step details if resuming
                    if (ImplementationPlan.CurrentStepIndex > 0)
                    {
                        sb.AppendLine($"**Resume from Step {ImplementationPlan.CurrentStepIndex + 1}**");
                        sb.AppendLine();
                    }

                    // Phase 3: Progressive detail reveal
                    if (useProgressiveReveal && ImplementationPlan.Steps.Count > 3)
                    {
                        sb.AppendLine("### Step Details (Progressive)");
                        sb.AppendLine();

                        var currentIndex = ImplementationPlan.CurrentStepIndex;

                        // Full details for current step
                        if (currentIndex < ImplementationPlan.Steps.Count)
                        {
                            var currentStep = ImplementationPlan.Steps[currentIndex];
                            sb.AppendLine($"**CURRENT STEP {currentStep.Index}: {currentStep.Title}** ⭐");
                            sb.AppendLine();
                            sb.AppendLine(currentStep.Description);
                            sb.AppendLine();

                            if (currentStep.FilesToCreate.Count > 0)
                            {
                                sb.AppendLine("Files to create:");
                                foreach (var file in currentStep.FilesToCreate)
                                {
                                    sb.AppendLine($"- {file}");
                                }
                                sb.AppendLine();
                            }

                            if (currentStep.FilesToModify.Count > 0)
                            {
                                sb.AppendLine("Files to modify:");
                                foreach (var file in currentStep.FilesToModify)
                                {
                                    sb.AppendLine($"- {file}");
                                }
                                sb.AppendLine();
                            }
                        }

                        // Medium details for next N steps
                        for (int i = currentIndex + 1; i < Math.Min(currentIndex + 1 + mediumDetailCount, ImplementationPlan.Steps.Count); i++)
                        {
                            var step = ImplementationPlan.Steps[i];
                            sb.AppendLine($"**Upcoming Step {step.Index}: {step.Title}**");
                            sb.AppendLine();
                            sb.AppendLine(step.Description);
                            sb.AppendLine();
                        }

                        // Summary only for remaining steps
                        if (currentIndex + 1 + mediumDetailCount < ImplementationPlan.Steps.Count)
                        {
                            sb.AppendLine("**Later Steps (Summary):**");
                            for (int i = currentIndex + 1 + mediumDetailCount; i < ImplementationPlan.Steps.Count; i++)
                            {
                                var step = ImplementationPlan.Steps[i];
                                var statusIcon = step.Status switch
                                {
                                    StepStatus.Completed => "[x]",
                                    StepStatus.Failed => "[!]",
                                    StepStatus.Skipped => "[-]",
                                    _ => "[ ]"
                                };
                                sb.AppendLine($"{statusIcon} Step {step.Index}: {step.Title}");
                            }
                            sb.AppendLine();
                        }
                    }
                    else
                    {
                        // Original behavior: Show full details for all pending/in-progress steps
                        sb.AppendLine("### Step Details");
                        sb.AppendLine();
                        foreach (var step in ImplementationPlan.Steps.Where(s => s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress))
                        {
                            sb.AppendLine($"**Step {step.Index}: {step.Title}**");
                            sb.AppendLine();
                            sb.AppendLine(step.Description);
                            sb.AppendLine();

                            if (step.FilesToCreate.Count > 0)
                            {
                                sb.AppendLine("Files to create:");
                                foreach (var file in step.FilesToCreate)
                                {
                                    sb.AppendLine($"- {file}");
                                }
                                sb.AppendLine();
                            }

                            if (step.FilesToModify.Count > 0)
                            {
                                sb.AppendLine("Files to modify:");
                                foreach (var file in step.FilesToModify)
                                {
                                    sb.AppendLine($"- {file}");
                                }
                                sb.AppendLine();
                            }
                        }
                    }
                }

                // Phase 4: For parallel mode, show details of assigned steps
                if (IsParallelMode())
                {
                    sb.AppendLine("### Your Assigned Step Details");
                    sb.AppendLine();
                    sb.AppendLine("Execute the following steps in order. Each step is independent and can be worked on separately.");
                    sb.AppendLine();

                    var firstPending = stepsToDisplay.FirstOrDefault(s => s.Status == StepStatus.Pending);
                    if (firstPending != null)
                    {
                        sb.AppendLine($"**START WITH: Step {firstPending.Index}: {firstPending.Title}** ⭐");
                        sb.AppendLine();
                        sb.AppendLine(firstPending.Description);
                        sb.AppendLine();

                        if (firstPending.FilesToCreate.Count > 0)
                        {
                            sb.AppendLine("Files to create:");
                            foreach (var file in firstPending.FilesToCreate)
                            {
                                sb.AppendLine($"- {file}");
                            }
                            sb.AppendLine();
                        }

                        if (firstPending.FilesToModify.Count > 0)
                        {
                            sb.AppendLine("Files to modify:");
                            foreach (var file in firstPending.FilesToModify)
                            {
                                sb.AppendLine($"- {file}");
                            }
                            sb.AppendLine();
                        }

                        // Show remaining assigned steps
                        var remainingSteps = stepsToDisplay.Where(s => s != firstPending && (s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress)).ToList();
                        if (remainingSteps.Count > 0)
                        {
                            sb.AppendLine("**Remaining Steps:**");
                            foreach (var step in remainingSteps)
                            {
                                sb.AppendLine($"- Step {step.Index}: {step.Title}");
                                sb.AppendLine($"  {step.Description}");
                                sb.AppendLine();
                            }
                        }
                    }
                }

                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Add task description
            sb.AppendLine("## Your Task");
            sb.AppendLine();
            sb.AppendLine(TaskDescription ?? "");
            sb.AppendLine();

            if (ImplementationPlan != null)
            {
                if (IsParallelMode())
                {
                    // Instructions for parallel mode
                    sb.AppendLine("**Important**: You are executing in PARALLEL MODE.");
                    sb.AppendLine("1. Work ONLY on your assigned steps listed above");
                    sb.AppendLine("2. Complete each step and call `update_plan_step` with status \"completed\"");
                    sb.AppendLine("3. If a step fails, call `update_plan_step` with status \"failed\" and explain why");
                    sb.AppendLine("4. Other Kobolds are working on different steps - do NOT modify files outside your assigned steps");
                }
                else
                {
                    // Instructions for sequential mode
                    sb.AppendLine("**Important**: Follow the implementation plan above. For each step:");
                    sb.AppendLine("1. Complete the step's work (create/modify files as specified)");
                    sb.AppendLine("2. Verify your work is correct");
                    sb.AppendLine("3. Call `update_plan_step` with the step number and status \"completed\"");
                    sb.AppendLine("4. Move to the next step");
                    sb.AppendLine();
                    sb.AppendLine("If a step fails, call `update_plan_step` with status \"failed\" and explain why.");
                    sb.AppendLine("If a step should be skipped, call `update_plan_step` with status \"skipped\" and explain why.");
                }
            }
            else if (!string.IsNullOrEmpty(SpecificationContext))
            {
                sb.AppendLine("**Important**: Keep the project specification in mind while completing this task. Ensure your implementation aligns with the overall project requirements and architecture described above.");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Phase 4: Checks if this Kobold is in parallel execution mode
        /// </summary>
        private bool IsParallelMode()
        {
            return _assignedStepIndices != null && _assignedStepIndices.Count > 0
                && ImplementationPlan != null && _assignedStepIndices.Count < ImplementationPlan.Steps.Count;
        }

        /// <summary>
        /// Appends workspace state information to the prompt
        /// </summary>
        private async Task AppendWorkspaceStateAsync(System.Text.StringBuilder sb, SharedPlanningContextService? sharedPlanningContext)
        {
            sb.AppendLine("## Workspace State");
            sb.AppendLine();

            try
            {
                var workspacePath = Agent.Options.WorkingDirectory;
                if (!Directory.Exists(workspacePath))
                {
                    sb.AppendLine("Workspace directory does not exist yet. You will be creating it.");
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                    return;
                }

                // Existing files, never inside .git, node_modules, bin, obj or .vs at any depth (TASK-296)
                var files = FirstPromptBudget.ListWorkspace(workspacePath);

                if (!files.Any())
                {
                    sb.AppendLine("The workspace is currently empty.");
                    sb.AppendLine();
                }
                else
                {
                    // Get files in use by other agents
                    HashSet<string>? filesInUse = null;
                    Dictionary<string, FileMetadata>? fileMetadata = null;
                    
                    if (sharedPlanningContext != null && !string.IsNullOrEmpty(ProjectId))
                    {
                        filesInUse = await sharedPlanningContext.GetFilesInUseAsync(ProjectId);
                        fileMetadata = await sharedPlanningContext.GetFileMetadataAsync(ProjectId);
                    }

                    sb.AppendLine("**Existing files in workspace:**");
                    sb.AppendLine();

                    // Categorize by type; a list over its budget names the first files and says how many it left out
                    var filesByCategory = files.Take(FirstPromptBudget.WorkspaceFiles)
                        .GroupBy(f => GetFileCategoryForDisplay(f))
                        .OrderBy(g => g.Key);

                    foreach (var category in filesByCategory)
                    {
                        sb.AppendLine($"**{category.Key}:**");
                        foreach (var file in category.OrderBy(f => f))
                        {
                            var inUseMarker = filesInUse != null && filesInUse.Contains(file) ? " 🔒 (being modified by another agent)" : "";
                            
                            // Add file purpose if available
                            var purpose = "";
                            if (fileMetadata != null && fileMetadata.TryGetValue(file, out var meta))
                            {
                                if (!string.IsNullOrWhiteSpace(meta.Purpose))
                                {
                                    var purposeText = meta.Purpose.Length > 100 
                                        ? meta.Purpose.Substring(0, 100) + "..." 
                                        : meta.Purpose;
                                    purpose = $"\n  Purpose: {purposeText}";
                                }
                            }
                            
                            sb.AppendLine($"- {file}{inUseMarker}{purpose}");
                        }
                        sb.AppendLine();
                    }
                    if (files.Count > FirstPromptBudget.WorkspaceFiles)
                    {
                        sb.AppendLine(FirstPromptBudget.MoreFiles(files.Count - FirstPromptBudget.WorkspaceFiles));
                        sb.AppendLine();
                    }

                    sb.AppendLine("**CRITICAL FILE RULES**: ");
                    sb.AppendLine("- Files listed above ALREADY EXIST - you MUST use `read_file` first, then `edit_file` to modify them");
                    sb.AppendLine("- **NEVER use `edit_file` without reading the file first** - you must see the actual content to provide the correct `old_text`");
                    sb.AppendLine("- **NEVER guess what's in a file** - always `read_file` to see the real content before editing");
                    sb.AppendLine("- Files marked 🔒 are currently being worked on - avoid modifying them to prevent conflicts");
                    sb.AppendLine("- Check the plan's `filesToCreate` vs `filesToModify` to know which operation to use");
                    sb.AppendLine("- Consider each file's purpose when deciding how to modify it");
                    sb.AppendLine("- Before using `write_file`, verify the file doesn't exist above");
                    sb.AppendLine();
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"⚠️ Could not read workspace state: {ex.Message}");
                sb.AppendLine("Proceed with caution - use list_files tool to check before creating files.");
                sb.AppendLine();
                _logger?.LogWarning(ex, "Failed to build workspace state for Kobold {KoboldId}", Id.ToString()[..8]);
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        /// <summary>
        /// Appends execution insights from similar tasks to help avoid repeating mistakes
        /// and benefit from past successes
        /// </summary>
        private async Task AppendExecutionInsightsAsync(
            System.Text.StringBuilder sb,
            SharedPlanningContextService? sharedPlanningContext)
        {
            if (sharedPlanningContext == null || string.IsNullOrEmpty(ProjectId))
            {
                return;
            }

            try
            {
                var hasAnyInsights = false;
                var insights = new System.Text.StringBuilder();

                // Get similar task insights from this project
                var similarTasks = await sharedPlanningContext.GetSimilarTaskInsightsAsync(
                    ProjectId, AgentType, maxResults: 5);

                if (similarTasks.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Similar Tasks in This Project");
                    insights.AppendLine();
                    insights.AppendLine("Recent tasks of your type completed successfully:");
                    insights.AppendLine();

                    foreach (var task in similarTasks.Take(3))
                    {
                        var duration = task.DurationSeconds < 60
                            ? $"{task.DurationSeconds:F0}s"
                            : $"{task.DurationSeconds / 60:F1}m";
                        insights.AppendLine($"- Completed in {duration} ({task.CompletedSteps}/{task.StepCount} steps, {task.TotalIterations} iterations)");

                        // CONTEXT SLIPPING FIX: Include lessons learned from similar tasks
                        if (task.ResolvedIssues.Any())
                        {
                            insights.AppendLine("  - Issues resolved:");
                            foreach (var issue in task.ResolvedIssues.Take(2))
                            {
                                var issueSummary = issue.Length > 80 ? issue.Substring(0, 80) + "..." : issue;
                                insights.AppendLine($"    • {issueSummary}");
                            }
                        }

                        if (task.SuccessfulPatterns.Any())
                        {
                            insights.AppendLine("  - What worked:");
                            foreach (var pattern in task.SuccessfulPatterns.Take(2))
                            {
                                var patternSummary = pattern.Length > 80 ? pattern.Substring(0, 80) + "..." : pattern;
                                insights.AppendLine($"    • {patternSummary}");
                            }
                        }
                    }
                    insights.AppendLine();
                }

                // Get cross-project insights
                var crossProjectInsights = await sharedPlanningContext.GetCrossProjectInsightsAsync(
                    ProjectId, AgentType, maxResults: 3);

                if (crossProjectInsights.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Cross-Project Patterns");
                    insights.AppendLine();
                    insights.AppendLine("Approaches that worked in similar projects:");
                    insights.AppendLine();

                    var avgSteps = crossProjectInsights.Any() ? crossProjectInsights.Average(i => i.StepCount) : 0;
                    var avgIterations = crossProjectInsights.Any() ? crossProjectInsights.Average(i => i.TotalIterations) : 0;

                    insights.AppendLine($"- Typical complexity: {avgSteps:F1} steps, {avgIterations:F0} iterations");

                    if (crossProjectInsights.Any(i => i.DurationSeconds < 30))
                    {
                        insights.AppendLine("- Quick tasks are often solvable in under 30 seconds");
                    }

                    insights.AppendLine();
                }

                // Get best practices for this agent type
                var bestPractices = await sharedPlanningContext.GetBestPracticesAsync(AgentType);
                if (bestPractices.Any())
                {
                    hasAnyInsights = true;
                    insights.AppendLine("### Best Practices for Your Agent Type");
                    insights.AppendLine();

                    foreach (var practice in bestPractices)
                    {
                        insights.AppendLine($"- **{practice.Key}**: {practice.Value}");
                    }
                    insights.AppendLine();
                }

                // Get related plans that worked on similar files
                if (ImplementationPlan != null && TaskId.HasValue)
                {
                    var relatedFiles = new List<string>();
                    foreach (var step in ImplementationPlan.Steps)
                    {
                        relatedFiles.AddRange(step.FilesToCreate);
                        relatedFiles.AddRange(step.FilesToModify);
                    }

                    if (relatedFiles.Any())
                    {
                        var relatedPlans = await sharedPlanningContext.GetRelatedPlansAsync(
                            ProjectId ?? "", TaskId.Value.ToString(), relatedFiles);

                        if (relatedPlans.Any())
                        {
                            hasAnyInsights = true;
                            insights.AppendLine("### Related Completed Tasks");
                            insights.AppendLine();
                            insights.AppendLine("These tasks worked on similar files. Review their approaches:");

                            foreach (var plan in relatedPlans.Take(3))
                            {
                                var taskDesc = plan.TaskDescription.Length > 50
                                    ? plan.TaskDescription.Substring(0, 50) + "..."
                                    : plan.TaskDescription;

                                insights.AppendLine($"- **{taskDesc}**");
                                insights.AppendLine($"  - Status: {plan.Status}");
                                insights.AppendLine($"  - Steps: {plan.CompletedStepsCount}/{plan.Steps.Count} completed");

                                // Show shared files
                                var sharedFiles = new HashSet<string>();
                                foreach (var step in plan.Steps)
                                {
                                    foreach (var file in step.FilesToCreate.Concat(step.FilesToModify))
                                    {
                                        if (relatedFiles.Contains(file))
                                        {
                                            sharedFiles.Add(file);
                                        }
                                    }
                                }

                                if (sharedFiles.Any())
                                {
                                    insights.AppendLine($"  - Shared files: {string.Join(", ", sharedFiles.Take(3))}{(sharedFiles.Count > 3 ? "..." : "")}");
                                }

                                insights.AppendLine();
                            }
                        }
                    }
                }

                // Only add the section if we have insights
                if (hasAnyInsights)
                {
                    sb.AppendLine("## Execution Insights");
                    sb.AppendLine();
                    sb.AppendLine("This section shows patterns from similar completed tasks. Use this information to:");
                    sb.AppendLine("- Avoid approaches that have failed before");
                    sb.AppendLine("- Follow patterns that have worked well");
                    sb.AppendLine("- Estimate task complexity realistically");
                    sb.AppendLine();
                    sb.AppendLine(insights.ToString());
                    sb.AppendLine("---");
                    sb.AppendLine();
                }
            }
            catch (Exception ex)
            {
                // Don't fail the prompt build if insights can't be loaded
                _logger?.LogDebug(ex, "Could not load execution insights for Kobold {KoboldId}", Id.ToString()[..8]);
            }
        }

        /// <summary>
        /// Appends mandatory execution rules: read-before-write, no duplicates, correct imports
        /// </summary>
        private void AppendExecutionRules(System.Text.StringBuilder sb)
        {
            sb.AppendLine("## MANDATORY EXECUTION RULES");
            sb.AppendLine();
            sb.AppendLine("### 1. Read Before Write (MANDATORY)");
            sb.AppendLine("Before EVERY file modification:");
            sb.AppendLine("- Use `read_file` to get the CURRENT contents of the file");
            sb.AppendLine("- Check what already exists — other tasks may have modified it since your plan was created");
            sb.AppendLine("- NEVER write a file based on what you THINK it contains — always read first");
            sb.AppendLine();
            sb.AppendLine("### 2. No Duplicate Declarations (MANDATORY)");
            sb.AppendLine("When modifying shared files (types, configs, entry points):");
            sb.AppendLine("- If an interface, class, function, or type ALREADY EXISTS in the file, do NOT declare a second copy");
            sb.AppendLine("- Instead: EXTEND or UPDATE the existing declaration");
            sb.AppendLine("- After writing, mentally verify: no duplicate `interface`, `class`, `function`, `type`, or `enum` names");
            sb.AppendLine();
            sb.AppendLine("### 3. Import Consistency (MANDATORY)");
            sb.AppendLine("- When importing from other modules, use the ACTUAL exported names (read the target file if unsure)");
            sb.AppendLine("- Match function signatures exactly: correct parameter count, types, and return types");
            sb.AppendLine("- Use consistent import extensions throughout the project (all `.js` or all `.ts`, not mixed)");
            sb.AppendLine();
            sb.AppendLine("### 4. No Spec Violations");
            sb.AppendLine("- Do NOT add runtime dependencies unless the spec explicitly allows them");
            sb.AppendLine("- Do NOT implement features marked as out-of-scope or future work");
            sb.AppendLine("- Do NOT add frameworks/libraries the spec forbids");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }

        /// <summary>
        /// Appends integration task protocol when this task has many dependencies.
        /// Forces the Kobold to read all dependency files before writing any code.
        /// </summary>
        private void AppendIntegrationProtocol(System.Text.StringBuilder sb)
        {
            // Count dependencies from the task description
            var dependencyCount = 0;
            if (ImplementationPlan?.Steps != null)
            {
                var allFilesToModify = ImplementationPlan.Steps
                    .SelectMany(s => s.FilesToModify)
                    .Distinct()
                    .Count();
                var allImports = ImplementationPlan.Steps
                    .SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify))
                    .Distinct()
                    .Count();
                dependencyCount = Math.Max(allFilesToModify, allImports);
            }

            // Also check task description for dependency markers
            if (TaskDescription != null)
            {
                var depMatches = System.Text.RegularExpressions.Regex.Matches(TaskDescription, @"depends on:\s*([^)]+)\)");
                foreach (System.Text.RegularExpressions.Match match in depMatches)
                {
                    dependencyCount = Math.Max(dependencyCount, match.Groups[1].Value.Split(',').Length);
                }
            }

            if (dependencyCount >= 4)
            {
                sb.AppendLine("## ⚡ INTEGRATION TASK PROTOCOL");
                sb.AppendLine();
                sb.AppendLine("This task integrates MULTIPLE modules. Before writing ANY code:");
                sb.AppendLine("1. **Read EVERY file** you will import from — use `read_file` on each dependency module");
                sb.AppendLine("2. **Note the EXACT** function signatures, constructor parameters, exported types, and interface shapes");
                sb.AppendLine("3. **Only then** start implementing, using the ACTUAL APIs you discovered");
                sb.AppendLine("4. **After writing**, verify: every import resolves, every function call matches its signature");
                sb.AppendLine();
                sb.AppendLine("Do NOT assume what a module exports — READ IT FIRST. API assumptions are the #1 cause of integration bugs.");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }
        }

        /// <summary>
        /// Appends file location guidelines to ensure files are created in correct directories
        /// </summary>
        private void AppendFileLocationGuidelines(System.Text.StringBuilder sb)
        {
            sb.AppendLine("## File Location Guidelines");
            sb.AppendLine();

            // Use project-specific structure if available
            var hasProjectGuidelines = ProjectStructure != null &&
                (ProjectStructure.DirectoryPurposes.Any() || ProjectStructure.FileLocationGuidelines.Any());

            if (hasProjectGuidelines && ProjectStructure != null)
            {
                if (ProjectStructure.NamingConventions.Any())
                {
                    sb.AppendLine("**Naming Conventions:**");
                    foreach (var convention in ProjectStructure.NamingConventions)
                    {
                        sb.AppendLine($"- {convention.Key}: {convention.Value}");
                    }
                    sb.AppendLine();
                }

                if (ProjectStructure.DirectoryPurposes.Any())
                {
                    sb.AppendLine("**Directory Organization:**");
                    foreach (var dir in ProjectStructure.DirectoryPurposes)
                    {
                        sb.AppendLine($"- `{dir.Key}`: {dir.Value}");
                    }
                    sb.AppendLine();
                }

                if (ProjectStructure.FileLocationGuidelines.Any())
                {
                    sb.AppendLine("**File Placement Rules (MUST FOLLOW):**");
                    foreach (var guideline in ProjectStructure.FileLocationGuidelines)
                    {
                        sb.AppendLine($"- {guideline.Key} files → `{guideline.Value}`");
                    }
                    sb.AppendLine();
                }
            }
            else
            {
                // Default file location guidelines when no project-specific structure is provided
                sb.AppendLine("**Default File Placement Rules (MUST FOLLOW):**");
                sb.AppendLine();
                sb.AppendLine("**Web Projects (HTML/JS/CSS):**");
                sb.AppendLine("- `index.html` → root folder (ONLY the main HTML entry point goes in root)");
                sb.AppendLine("- JavaScript/TypeScript files → `js/` or `src/` folder (e.g., `js/app.js`) - **NEVER in root**");
                sb.AppendLine("- CSS/Stylesheets → `css/` folder (e.g., `css/styles.css`) - **NEVER in root**");
                sb.AppendLine("- Images/Assets → `assets/` or `assets/images/` folder");
                sb.AppendLine("- Components → `components/` folder for reusable UI pieces");
                sb.AppendLine();
                sb.AppendLine("**Backend Projects:**");
                sb.AppendLine("- Source code → `src/` folder");
                sb.AppendLine("- Tests → `tests/` folder");
                sb.AppendLine("- Configuration → `config/` folder");
                sb.AppendLine();
            }

            sb.AppendLine("**CRITICAL**: `.js`, `.ts`, and `.css` files must **NEVER** be placed in the root folder.");
            sb.AppendLine("Only config files (package.json, tsconfig.json) and HTML entry points (index.html) belong in root.");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }

        /// <summary>
        /// Categorizes a file by its type for display in prompts
        /// </summary>
        /// <summary>
        /// Extracts public API signatures (exports, public classes, functions) from workspace source files.
        /// Returns a dictionary mapping relative file paths to lists of API signatures.
        /// </summary>
        private Dictionary<string, List<string>> ExtractModuleApis(string workspacePath)
        {
            var apis = new Dictionary<string, List<string>>();
            var extensions = new[] { ".ts", ".js", ".cs", ".py" };

            var files = Directory.GetFiles(workspacePath, "*.*", SearchOption.AllDirectories)
                .Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Where(f => !f.Contains("node_modules") && !f.Contains(".git") && !f.Contains("bin") && !f.Contains("obj") && !f.Contains("test", StringComparison.OrdinalIgnoreCase))
                .Take(30); // Limit to prevent excessive reading

            foreach (var file in files)
            {
                try
                {
                    var content = File.ReadAllText(file);
                    var relativePath = Path.GetRelativePath(workspacePath, file).Replace('\\', '/');
                    var signatures = new List<string>();
                    var ext = Path.GetExtension(file).ToLowerInvariant();

                    foreach (var line in content.Split('\n'))
                    {
                        var trimmed = line.Trim();

                        if (ext is ".ts" or ".js")
                        {
                            // TypeScript/JavaScript: export statements, exported functions, classes, interfaces
                            if (trimmed.StartsWith("export ") || trimmed.StartsWith("export{"))
                            {
                                signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                            }
                        }
                        else if (ext == ".cs")
                        {
                            // C#: public class/interface/method declarations
                            if (trimmed.StartsWith("public ") && (trimmed.Contains("class ") || trimmed.Contains("interface ") || trimmed.Contains("(") || trimmed.Contains("enum ")))
                            {
                                signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                            }
                        }
                        else if (ext == ".py")
                        {
                            // Python: top-level function/class definitions
                            if ((trimmed.StartsWith("def ") || trimmed.StartsWith("class ")) && !trimmed.StartsWith("def _"))
                            {
                                signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                            }
                        }
                    }

                    if (signatures.Count > 0)
                    {
                        apis[relativePath] = signatures.Take(20).ToList(); // Limit per file
                    }
                }
                catch
                {
                    // Skip files that can't be read
                }
            }

            return apis;
        }

        /// <summary>
        /// Extracts API signatures from a single file's content.
        /// Used to register exports with SharedPlanningContextService for cross-branch visibility.
        /// </summary>
        internal static List<string> ExtractApiSignaturesFromContent(string content, string ext)
        {
            var signatures = new List<string>();
            foreach (var line in content.Split('\n'))
            {
                var trimmed = line.Trim();
                if (ext is ".ts" or ".js")
                {
                    if (trimmed.StartsWith("export ") || trimmed.StartsWith("export{"))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
                else if (ext == ".cs")
                {
                    if (trimmed.StartsWith("public ") && (trimmed.Contains("class ") || trimmed.Contains("interface ") || trimmed.Contains("(") || trimmed.Contains("enum ")))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
                else if (ext == ".py")
                {
                    if ((trimmed.StartsWith("def ") || trimmed.StartsWith("class ")) && !trimmed.StartsWith("def _"))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
            }
            return signatures.Take(20).ToList();
        }

        private string GetFileCategoryForDisplay(string filePath)
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext switch
            {
                ".cs" => "C# Source Files",
                ".csproj" => "Project Files",
                ".sln" or ".slnx" => "Solution Files",
                ".json" => "Configuration Files",
                ".js" or ".ts" => "JavaScript/TypeScript",
                ".jsx" or ".tsx" => "React Components",
                ".css" or ".scss" or ".sass" => "Stylesheets",
                ".html" or ".htm" => "HTML Files",
                ".md" => "Documentation",
                ".xml" => "XML Files",
                ".yml" or ".yaml" => "YAML Configuration",
                ".txt" => "Text Files",
                ".py" => "Python Files",
                ".java" => "Java Files",
                ".cpp" or ".hpp" or ".h" or ".c" => "C/C++ Files",
                ".go" => "Go Files",
                ".rs" => "Rust Files",
                _ => "Other Files"
            };
        }

        /// <summary>
        /// Updates the plan status after execution
        /// </summary>
        private async Task UpdatePlanStatusAsync(KoboldPlanService? planService, bool success, string? errorMessage = null)
        {
            if (ImplementationPlan == null)
            {
                return;
            }

            if (success)
            {
                // Log current step statuses for debugging
                var statusCounts = ImplementationPlan.Steps
                    .GroupBy(s => s.Status)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                var statusSummary = string.Join(", ", statusCounts.Select(kvp => $"{kvp.Key}: {kvp.Value}"));
                _logger?.LogDebug("Kobold {KoboldId} plan step status summary: {StatusSummary} at {Timestamp:o}", 
                    Id.ToString()[..8], statusSummary, DateTime.UtcNow);

                // Only mark the plan as completed if all steps succeeded (TASK-282: a failed step fails the run instead)
                var allStepsFinished = ImplementationPlan.Steps.All(RunOutcomePolicy.Succeeded);

                if (allStepsFinished)
                {
                    _logger?.LogInformation("Kobold {KoboldId} all steps finished - marking plan as completed at {Timestamp:o}", 
                        Id.ToString()[..8], DateTime.UtcNow);
                    ImplementationPlan.MarkCompleted();
                }
                else
                {
                    // Get list of unfinished steps for detailed logging
                    var pendingSteps = ImplementationPlan.Steps
                        .Where(s => s.Status == StepStatus.Pending || s.Status == StepStatus.InProgress)
                        .Select(s => $"Step {s.Index}: {s.Title}")
                        .ToList();
                    
                    _logger?.LogWarning(
                        "Kobold {KoboldId} plan has {PendingCount} unfinished steps, keeping in InProgress. " +
                        "First steps: {FirstSteps} at {Timestamp:o}",
                        Id.ToString()[..8], pendingSteps.Count, string.Join("; ", pendingSteps.Take(3)), DateTime.UtcNow);
                    
                    // Agent finished but not all steps are done - keep plan in progress for resumption
                    ImplementationPlan.AddLogEntry(
                        $"Kobold {Id.ToString()[..8]} finished work session, " +
                        $"{ImplementationPlan.CompletedStepsCount}/{ImplementationPlan.Steps.Count} steps completed. " +
                        $"Unfinished: {string.Join(", ", pendingSteps.Select(p => p.Split(':')[0]).Take(5))}"
                    );
                }
            }
            else
            {
                ImplementationPlan.MarkFailed(errorMessage ?? "Unknown error");
            }

            if (planService != null && !string.IsNullOrEmpty(ProjectId))
            {
                // Flush to ensure final state is saved immediately (bypasses debouncing)
                await planService.FlushPlanAsync(ProjectId, ImplementationPlan.TaskId);
            }
        }

        /// <summary>
        /// Gets whether this Kobold has completed its work (successfully or with error)
        /// </summary>
        public bool IsComplete => Status == KoboldStatus.Done || Status == KoboldStatus.Failed;

        /// <summary>
        /// Gets whether this Kobold completed successfully (no error)
        /// </summary>
        public bool IsSuccess => Status == KoboldStatus.Done && string.IsNullOrEmpty(ErrorMessage);

        /// <summary>
        /// Gets whether this Kobold failed (has error or Failed status)
        /// </summary>
        public bool HasError => Status == KoboldStatus.Failed || !string.IsNullOrEmpty(ErrorMessage);

        /// <summary>
        /// Gets whether this Kobold was marked as stuck (timed out)
        /// </summary>
        public bool IsStuck { get; private set; }

        /// <summary>
        /// Validates whether a step's file expectations were met.
        /// Checks if files marked for creation exist and files marked for modification were touched.
        /// </summary>
        /// <param name="step">The step to validate</param>
        /// <returns>True if validation passed, false otherwise</returns>
        /// <summary>
        /// Validates whether a step's file expectations were met using the validation service.
        /// </summary>
        /// <param name="step">The step to validate</param>
        /// <returns>True if validation passed, false otherwise with list of issues</returns>
        private async Task<(bool success, List<string> issues)> ValidateStepCompletionAsync(ImplementationStep step)
        {
            // Phase 3: Use validation service
            var result = await _validationService.ValidateStepAsync(step, Agent.Options.WorkingDirectory);
            return (result.Success, result.AllIssues);
        }

        /// <summary>
        /// Validates and logs file completion for steps in the plan.
        /// This is advisory only - doesn't change step status.
        /// </summary>
        private async Task ValidateAndLogStepCompletionAsync(KoboldImplementationPlan plan)
        {
            foreach (var step in plan.Steps.Where(s => s.Status == StepStatus.Completed))
            {
                var (success, issues) = await ValidateStepCompletionAsync(step);
                
                if (!success && issues.Count > 0)
                {
                    var issuesSummary = string.Join("; ", issues.Take(3));
                    _logger?.LogWarning(
                        "⚠ Step {StepIndex} marked complete but validation found issues: {Issues}",
                        step.Index, issuesSummary);
                }
            }
        }

        /// <summary>
        /// Marks this Kobold as stuck due to exceeding the timeout threshold.
        /// Forces transition to Failed status with an error message.
        /// </summary>
        /// <param name="workingDuration">How long the Kobold was working</param>
        /// <param name="timeout">The timeout threshold that was exceeded</param>
        public void MarkAsStuck(TimeSpan workingDuration, TimeSpan timeout)
        {
            if (Status != KoboldStatus.Working)
            {
                return; // Only working Kobolds can be marked as stuck
            }

            IsStuck = true;
            ErrorMessage = $"Kobold timed out after {workingDuration.TotalMinutes:F1} minutes (threshold: {timeout.TotalMinutes:F0} minutes)";
            Status = KoboldStatus.Failed;
            CompletedAt = DateTime.UtcNow;
        }

        /// <summary>
        /// Resets the Kobold to unassigned state (for reuse)
        /// </summary>
        public void Reset()
        {
            TaskId = null;
            TaskDescription = null;
            ProjectId = null;
            SpecificationContext = null;
            _assignedSpecificationText = null;
            _assignedSpecificationHash = null;
            _assignedSpecificationVersion = 1;
            ImplementationPlan = null;
            Status = KoboldStatus.Unassigned;
            AssignedAt = null;
            StartedAt = null;
            LastLlmResponseAt = null;
            CompletedAt = null;
            ErrorMessage = null;
            Failure = null;
            IsStuck = false;
        }

        /// <summary>
        /// Gets a string representation of this Kobold
        /// </summary>
        public override string ToString()
        {
            var taskInfo = TaskId.HasValue ? $"Task: {TaskId}" : "No task";
            return $"Kobold {Id.ToString()[..8]} ({AgentType}) - {Status} - {taskInfo}";
        }
    }
}
