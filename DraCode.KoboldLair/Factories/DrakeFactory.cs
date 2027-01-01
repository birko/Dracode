using Birko.VersionControl.Git;
using Birko.AI.Orchestration.Models;
using Birko.EventBus;
using Birko.AI;
using Birko.AI.Providers;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using Birko.AI.Resilience.Services;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Factories
{
    /// <summary>
    /// Factory for creating and managing Drake supervisors.
    /// Each Drake monitors a specific task output path from the Wyvern.
    /// Supports creating Drakes with implementation planning capabilities.
    /// </summary>
    public class DrakeFactory
    {
        private readonly KoboldFactory _koboldFactory;
        private readonly ProviderConfigurationService _providerConfigService;
        private readonly IProjectRepository? _projectRepository;
        private readonly ITaskRepository? _taskRepository;
        private readonly GitService? _gitService;
        private readonly ProviderCircuitBreaker? _circuitBreaker;
        private readonly SharedPlanningContextService? _sharedPlanningContext;
        private readonly IEventBus? _eventBus;
        private readonly SqlPendingDecisionRepository? _pendingDecisions;
        private readonly ProviderRateLimiter? _rateLimiter;
        private readonly CostTrackingService? _costTracker;
        private readonly ILoggerFactory? _loggerFactory;
        private readonly KoboldLairConfiguration _koboldLairConfig;
        private readonly string _projectsPath;
        private readonly bool _planningEnabled;
        private readonly bool _allowPlanModifications;
        private readonly bool _autoApproveModifications;
        private readonly bool _filterFilesByPlan;
        private readonly Dictionary<string, Drake> _drakes;
        private readonly Dictionary<string, string?> _drakeProjectIds; // Maps drake name to project ID
        private readonly HashSet<string> _workSlotHolders = new(); // Drakes doing work, bounded per project (TASK-316)
        private readonly Dictionary<string, int> _drakeHolds = new(); // Runs started directly on a Drake (TASK-384)
        private readonly object _lock = new object();

        /// <summary>
        /// Optional callback invoked when a feature's tasks are all complete and its branch is ready for merge.
        /// Parameters: projectName, featureName, branchName
        /// </summary>
        public Action<string, string, string>? OnFeatureBranchReady { get; set; }

        /// <summary>
        /// Optional callback invoked when a completed feature has unfinished work again (TASK-351): its branch is no longer
        /// ready for merge. Parameters: projectName, branchName
        /// </summary>
        public Action<string, string>? OnFeatureBranchReopened { get; set; }

        /// <summary>
        /// Optional callback invoked when an escalation is raised and handled by Drake.
        /// Parameters: projectName, escalationAlert, resolution
        /// </summary>
        public Action<string, EscalationAlert, string>? OnEscalation { get; set; }

        /// <summary>Chooses automatic or human resolution for escalations (TASK-023 provides one); null keeps them automatic.</summary>
        public IEscalationDispositionPolicy? DispositionPolicy { get; set; }

        /// <summary>How much Kobolds may ask a person (TASK-023 provides one); null allows every question, no cap.</summary>
        public IAskHumanPolicy? AskHumanPolicy { get; set; }

        /// <summary>Which changes answering an escalation wait for a person (TASK-255); none when unset.</summary>
        public IProposalApprovalPolicy? ProposalPolicy { get; set; }

        /// <summary>
        /// The question chain the pipeline's questions climb before they reach a person (TASK-201, FEATURE-078 D18, D24).
        /// With no level registered, every question reaches the person, as before the chain.
        /// </summary>
        public QuestionChain Chain { get; set; } = new();

        /// <summary>
        /// The checkers every finished task goes through before Done (TASK-217, FEATURE-078 D8, D30), handed to each Drake.
        /// Empty: a task is judged by the acceptance check's own checks only, as before.
        /// </summary>
        public Services.Checks.TaskCheckRunner TaskChecks { get; set; } = new();

        /// <summary>
        /// The project's Wyvern for each Drake this factory creates (TASK-225); <see cref="ProjectService"/> sets it. Null
        /// leaves Drakes without one, as tests that build a factory alone do.
        /// </summary>
        public Func<string, Orchestrators.Wyvern?>? WyvernForProject { get; set; }

        /// <summary>Raised when a task parks on a decision a person must answer. Parameters: projectName, decision.</summary>
        public Action<string, PendingDecision>? OnDecisionRequired { get; set; }

        /// <summary>Raised when a pending decision is answered or times out. Parameters: projectName, decision.</summary>
        public Action<string, PendingDecision>? OnDecisionResolved { get; set; }

        /// <summary>
        /// Creates a new DrakeFactory
        /// </summary>
        /// <param name="koboldFactory">Kobold factory for creating workers</param>
        /// <param name="providerConfigService">Provider configuration service</param>
        /// <param name="koboldLairConfig">KoboldLair configuration (extracts projectsPath and planning settings internally)</param>
        /// <param name="loggerFactory">Optional logger factory for Drake logging</param>
        /// <param name="gitService">Optional git service for committing changes on task completion</param>
        /// <param name="projectRepository">Optional project repository for resolving project paths and per-project parallel limits</param>
        /// <param name="circuitBreaker">Optional circuit breaker for provider failure tracking</param>
        /// <param name="sharedPlanningContext">Optional shared planning context service for cross-agent coordination</param>
        public DrakeFactory(
            KoboldFactory koboldFactory,
            ProviderConfigurationService providerConfigService,
            KoboldLairConfiguration koboldLairConfig,
            ILoggerFactory? loggerFactory = null,
            GitService? gitService = null,
            IProjectRepository? projectRepository = null,
            ProviderCircuitBreaker? circuitBreaker = null,
            SharedPlanningContextService? sharedPlanningContext = null,
            ITaskRepository? taskRepository = null,
            IEventBus? eventBus = null,
            ProviderRateLimiter? rateLimiter = null,
            CostTrackingService? costTracker = null,
            SqlPendingDecisionRepository? pendingDecisions = null)
        {
            _rateLimiter = rateLimiter;
            _costTracker = costTracker;
            _koboldFactory = koboldFactory;
            _providerConfigService = providerConfigService;
            _koboldLairConfig = koboldLairConfig;
            _projectRepository = projectRepository;
            _taskRepository = taskRepository;
            _loggerFactory = loggerFactory;
            _gitService = gitService;
            _circuitBreaker = circuitBreaker;
            _sharedPlanningContext = sharedPlanningContext;
            _eventBus = eventBus;
            _pendingDecisions = pendingDecisions;

            // Extract configuration values from koboldLairConfig
            _projectsPath = koboldLairConfig.ProjectsPath ?? "./projects";
            _planningEnabled = koboldLairConfig.Planning?.Enabled ?? true;
            // Retired by TASK-311 with the basic plan path: every plan run detects its steps
            if (koboldLairConfig.Planning?.UseEnhancedExecution == false)
                _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(
                    "KoboldLair:Planning:UseEnhancedExecution is false, but the basic plan path it chose was removed (TASK-311); the setting is ignored");
            _allowPlanModifications = koboldLairConfig.Planning?.AllowPlanModifications ?? false;
            _autoApproveModifications = koboldLairConfig.Planning?.AutoApproveModifications ?? false;
            _filterFilesByPlan = koboldLairConfig.Planning?.FilterFilesByPlan ?? true;
            
            _drakes = new Dictionary<string, Drake>();
            _drakeProjectIds = new Dictionary<string, string?>();
        }

        /// <summary>
        /// The server's plan service (TASK-267), with its SQLite store: every Drake saves and loads plans through it. Unset
        /// (tests, a host without it), each Drake builds a file-only one as before.
        /// </summary>
        public KoboldPlanService? PlanService { get; set; }

        /// <summary>
        /// The cross-step coherence check (TASK-028), set at startup on the planner's model; handed to Drakes only while
        /// <c>Planning:CoherenceCheck</c> is on.
        /// </summary>
        public IPlanCoherenceCheck? CoherenceCheck { get; set; }

        /// <summary>
        /// The handoff note writer (TASK-274), set at startup on the planner's model; handed to Drakes only while
        /// <c>Planning:HandoffNotes</c> is on.
        /// </summary>
        public Agents.IHandoffNoteWriter? HandoffNotes { get; set; }

        /// <summary>
        /// The task-spend reader (project, task, baseline) Drakes hand their Kobolds (TASK-027): null unless <c>Reflection:SpendAware</c> and cost
        /// tracking are both on and there is a cost tracker, so with either off nothing changes.
        /// </summary>
        public static Func<string, string, double, CancellationToken, Task<SpendSnapshot?>>? SpendReaderFor(
            KoboldLairConfiguration config, CostTrackingService? tracker)
        {
            if (tracker == null || config.Reflection?.SpendAware != true || config.CostTracking?.Enabled != true)
                return null;
            var budget = config.CostTracking.Budget;
            return async (projectId, taskId, baseline, ct) => await TaskSpend.ReadAsync(tracker, budget, projectId, taskId, baseline, ct);
        }

        /// <summary>
        /// Creates a Drake supervisor that monitors tasks from a specific Wyvern output path
        /// </summary>
        /// <param name="taskFilePath">Path to the Wyvern task markdown file</param>
        /// <param name="drakeName">Optional name for the Drake (uses file path if not specified)</param>
        /// <param name="provider">Optional provider override</param>
        /// <param name="model">Optional model override</param>
        /// <param name="specificationPath">Optional path to project specification</param>
        /// <param name="projectId">Optional project identifier for resource limiting</param>
        /// <returns>Created Drake instance</returns>
        public Drake CreateDrake(
            string taskFilePath,
            string? drakeName = null,
            string? provider = null,
            string? model = null,
            string? specificationPath = null,
            string? projectId = null)
        {
            var name = drakeName ?? taskFilePath;

            // Quick check if Drake already exists (avoids expensive initialization)
            lock (_lock)
            {
                if (_drakes.ContainsKey(name))
                {
                    throw new InvalidOperationException($"Drake with name '{name}' already exists");
                }
            }

            // Perform expensive initialization outside the lock
            // Get provider settings
            string effectiveProvider;
            Dictionary<string, string> config;
            AgentOptions options;

            if (provider != null)
            {
                options = _providerConfigService.GetProviderSettingsForAgent("wyvern").options;
                // An override is a provider *name*: resolve its type and its own config (TASK-089).
                (effectiveProvider, config, _) = _providerConfigService.GetProviderSettingsByName(provider, model: model);
            }
            else
            {
                (effectiveProvider, config, options) = _providerConfigService.GetProviderSettingsForAgent("wyvern");
            }

            // Create task tracker by reading the file if it exists
            var taskTracker = new TaskTracker
            {
                Repository = _taskRepository,
                Logger = _loggerFactory?.CreateLogger<TaskTracker>(),
                ProjectId = projectId,
                AreaName = ExtractAreaName(taskFilePath)
            };
            if (File.Exists(taskFilePath))
            {
                // Load existing tasks from file
                LoadTasksFromFile(taskTracker, taskFilePath);

                // Back-fill database rows for tasks that only exist in the file (TASK-091) — loading never
                // adds them, so later status updates would target rows that do not exist.
                var backfillLogger = _loggerFactory?.CreateLogger<DrakeFactory>();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var added = await taskTracker.EnsureInRepositoryAsync();
                        if (added > 0)
                            backfillLogger?.LogInformation("Added {Count} missing task rows for {TaskFile}", added, taskFilePath);
                    }
                    catch (Exception ex)
                    {
                        backfillLogger?.LogError(ex, "Failed to back-fill task rows for {TaskFile}", taskFilePath);
                    }
                });
            }

            // Create logger for Drake
            var logger = _loggerFactory?.CreateLogger<Drake>();

            // Create plan service and planner agent if planning is enabled
            KoboldPlanService? planService = null;
            KoboldPlannerAgent? plannerAgent = null;

            if (_planningEnabled)
            {
                // The server's one plan service, with its SQLite store, when set (TASK-267): each Drake used to build its
                // own, file-only and with its own save queues, so a plan another part of the server saved or read could
                // differ from the one its runs saw
                planService = PlanService ?? new KoboldPlanService(
                    _projectsPath,
                    _loggerFactory?.CreateLogger<KoboldPlanService>(),
                    _projectRepository
                );

                // Create planner agent using kobold provider settings
                var (plannerProvider, plannerConfig, plannerOptions) =
                    _providerConfigService.GetProviderSettingsForAgent("kobold");

                // Set working directory: existing projects use source path, new projects use workspace subfolder
                var resolvedWorkspace = ResolveWorkspaceForProject(projectId, taskFilePath);
                if (!string.IsNullOrEmpty(resolvedWorkspace))
                {
                    plannerOptions.WorkingDirectory = resolvedWorkspace;
                }

                plannerAgent = (KoboldPlannerAgent)KoboldLairAgentFactory.Create(
                    plannerProvider,
                    _koboldLairConfig,
                    plannerOptions,
                    plannerConfig,
                    "kobold-planner",
                    _rateLimiter,
                    _costTracker,
                    _loggerFactory?.CreateLogger<TrackedLlmProvider>(),
                    projectId);
            }

            // Create implementation service for specification tracking
            ProjectImplementationService? implementationService = null;
            if (_projectRepository != null && !string.IsNullOrEmpty(projectId))
            {
                implementationService = new ProjectImplementationService(
                    _projectsPath,
                    _projectRepository,
                    _loggerFactory?.CreateLogger<ProjectImplementationService>());
            }
            // Create the Drake with all dependencies including plan service and project repository
            var drake = new Drake(
                _koboldFactory,
                taskTracker,
                taskFilePath,
                effectiveProvider,
                config,
                options,
                specificationPath,
                projectId,
                logger,
                _providerConfigService,
                _projectRepository,
                _gitService,
                planService,
                plannerAgent,
                _circuitBreaker,
                _planningEnabled,
                _allowPlanModifications,
                _autoApproveModifications,
                _filterFilesByPlan,
                _sharedPlanningContext,
                implementationService,
                _koboldLairConfig.Planning,
                OnEscalation,
                _eventBus,
                _pendingDecisions,
                DispositionPolicy,
                AskHumanPolicy,
                OnDecisionRequired,
                OnDecisionResolved,
                _koboldLairConfig.Verification
            )
            {
                QuestionChain = Chain,
                TaskChecks = TaskChecks,
                ResolutionFeedback = _koboldLairConfig.Planning?.ResolutionFeedback ?? true,
                ProposalPolicy = ProposalPolicy,
                RequireCommandSandbox = _koboldLairConfig.Security?.RequireCommandSandbox ?? false,
                ReflectionConfig = _koboldLairConfig.Reflection,
                SpendReader = SpendReaderFor(_koboldLairConfig, _costTracker),
                CoherenceCheck = _koboldLairConfig.Planning?.CoherenceCheck == true ? CoherenceCheck : null,
                HandoffNotes = _koboldLairConfig.Planning?.HandoffNotes != false ? HandoffNotes : null
            };

            // The project's lifecycle layer switch, read live so turning it on or off reaches a running Drake (TASK-211)
            if (!string.IsNullOrEmpty(projectId) && _projectRepository is { } projects)
            {
                drake.LifecycleEnabled = () => projects.GetById(projectId)?.LifecycleEnabled ?? false;
                drake.OnTasksSaved = () => AfterTasksSavedAsync(projectId);
            }

            // The project's Wyvern, with its saved analysis and Wyrm's recommendation (TASK-225): Kobolds' constraints and
            // structure, escalation refinement and feature status all read it through the Drake
            if (!string.IsNullOrEmpty(projectId) && WyvernForProject?.Invoke(projectId) is { } wyvern)
                drake.SetWyvern(wyvern);

            // Lock only for dictionary insertion, with race condition check
            lock (_lock)
            {
                // Double-check in case another thread created it while we were initializing
                if (_drakes.ContainsKey(name))
                {
                    throw new InvalidOperationException($"Drake with name '{name}' already exists (race condition)");
                }

                _drakes[name] = drake;
                _drakeProjectIds[name] = projectId;

                return drake;
            }
        }

        /// <summary>
        /// Gets the count of active drakes for a specific project
        /// </summary>
        public int GetActiveDrakeCountForProject(string? projectId)
        {
            lock (_lock)
            {
                return _drakeProjectIds.Count(kvp => kvp.Value == projectId);
            }
        }

        /// <summary>
        /// Lets a Drake start work when the project's Drake limit allows it (TASK-316). The limit
        /// (<c>MaxParallelDrakes</c>, or the project's <c>drake.maxParallel</c>) bounds the Drakes doing work, not the Drakes
        /// that exist: an area waiting on a failed or parked task keeps its Drake (TASK-287) without holding a slot, so it
        /// no longer keeps another area's ready work from starting. True when the Drake holds a slot already or one is free.
        /// </summary>
        public bool TryHoldWorkSlot(string drakeName)
        {
            string? projectId;
            lock (_lock)
            {
                if (_workSlotHolders.Contains(drakeName))
                    return true;
                if (!_drakeProjectIds.TryGetValue(drakeName, out projectId))
                    return false;
            }

            var maxAllowed = AgentLimitResolver.GetMaxParallel(_projectRepository, _koboldLairConfig.Limits, projectId, "drake");
            lock (_lock)
            {
                if (_workSlotHolders.Contains(drakeName))
                    return true;
                var held = _workSlotHolders.Count(n => _drakeProjectIds.TryGetValue(n, out var p) && p == projectId);
                if (held >= maxAllowed || !_drakeProjectIds.ContainsKey(drakeName))
                    return false;
                _workSlotHolders.Add(drakeName);
                return true;
            }
        }

        /// <summary>Frees a Drake's work slot: it has nothing running and nothing ready (TASK-316).</summary>
        public void ReleaseWorkSlot(string drakeName)
        {
            lock (_lock)
                _workSlotHolders.Remove(drakeName);
        }

        /// <summary>Whether a Drake holds one of its project's work slots (TASK-316).</summary>
        public bool HoldsWorkSlot(string drakeName)
        {
            lock (_lock)
                return _workSlotHolders.Contains(drakeName);
        }

        /// <summary>
        /// Gets an existing Drake by name
        /// </summary>
        public Drake? GetDrake(string drakeName)
        {
            lock (_lock)
            {
                return _drakes.TryGetValue(drakeName, out var drake) ? drake : null;
            }
        }

        /// <summary>
        /// The Drake of that name, made by <paramref name="create"/> when there is none, kept from being removed until the
        /// hold is disposed (TASK-384): a run started directly works through the area's one Drake, the pipeline's too, whose
        /// cycle would remove it once its tasks are finished, before the run's work is committed.
        /// </summary>
        public DrakeHold HoldDrake(string drakeName, Func<Drake> create)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_drakes.TryGetValue(drakeName, out var drake))
                    {
                        _drakeHolds[drakeName] = _drakeHolds.GetValueOrDefault(drakeName) + 1;
                        return new DrakeHold(this, drakeName, drake);
                    }
                }
                try
                {
                    create();
                }
                catch (InvalidOperationException) when (GetDrake(drakeName) != null)
                {
                    // The pipeline made it meanwhile: that one is held
                }
            }
        }

        /// <summary>Whether a run started directly holds the Drake (TASK-384).</summary>
        public bool IsDrakeHeld(string drakeName)
        {
            lock (_lock)
                return _drakeHolds.ContainsKey(drakeName);
        }

        /// <summary>A Drake held by a run started directly; <see cref="HoldDrake"/>.</summary>
        public sealed class DrakeHold(DrakeFactory factory, string name, Drake drake) : IDisposable
        {
            private int _released;

            public Drake Drake => drake;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                lock (factory._lock)
                {
                    var left = factory._drakeHolds.GetValueOrDefault(name) - 1;
                    if (left > 0) factory._drakeHolds[name] = left;
                    else factory._drakeHolds.Remove(name);
                }
            }
        }

        /// <summary>
        /// Gets all Drakes
        /// </summary>
        public IReadOnlyCollection<Drake> GetAllDrakes()
        {
            lock (_lock)
            {
                return _drakes.Values.ToList();
            }
        }

        /// <summary>
        /// Gets all Drakes associated with a specific project
        /// </summary>
        /// <param name="projectId">Project identifier</param>
        /// <returns>List of Drake instances with their names</returns>
        public List<(Drake Drake, string Name)> GetDrakesForProject(string projectId)
        {
            lock (_lock)
            {
                return _drakeProjectIds
                    .Where(kvp => kvp.Value == projectId)
                    .Select(kvp => (_drakes[kvp.Key], kvp.Key))
                    .ToList();
            }
        }

        /// <summary>
        /// The analyzer's questions for a project (TASK-170, FEATURE-078 D26), asked since <paramref name="since"/>: decisions
        /// on the whole project, with no task. Empty without a decision store.
        /// </summary>
        public async Task<IReadOnlyList<PendingDecision>> ProjectQuestionsAsync(string projectId, DateTime since) =>
            _pendingDecisions == null
                ? Array.Empty<PendingDecision>()
                : await _pendingDecisions.GetProjectLevelAsync(projectId, since);

        /// <summary>Whether the project's analysis waits on a person: one of its project-level questions is still open.</summary>
        public async Task<bool> ProjectWaitsOnPersonAsync(string projectId) =>
            _pendingDecisions != null
            && (await _pendingDecisions.GetUnresolvedForProjectAsync(projectId)).Any(d => d.TaskId.Length == 0);

        /// <summary>
        /// Whether the analyzer may ask a person for this project: a decision store exists and the ask policy allows it
        /// (a policy that fails allows, as for a Kobold's <c>ask_human</c>).
        /// </summary>
        public bool CanAskForProject(string projectId)
        {
            if (_pendingDecisions == null)
                return false;
            try
            {
                return (AskHumanPolicy ?? UnrestrictedAskHumanPolicy.Instance).For(projectId).Allow;
            }
            catch (Exception ex)
            {
                _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Ask-human policy failed for {ProjectId}; allowing", projectId);
                return true;
            }
        }

        /// <summary>
        /// Stores the analyzer's questions as decisions on the whole project (an empty task id, <see cref="PendingDecisionSource.AskHuman"/>,
        /// no timeout) and raises a card for each (TASK-170). The project's analysis then waits until every one is answered.
        /// Returns the stored decisions; none when asking is not possible here.
        /// </summary>
        public async Task<IReadOnlyList<PendingDecision>> AskProjectQuestionsAsync(string projectId, IEnumerable<AskHumanQuestion> questions)
        {
            if (!CanAskForProject(projectId))
                return Array.Empty<PendingDecision>();
            var projectName = _projectRepository?.GetById(projectId)?.Name ?? projectId;
            var asked = new List<PendingDecision>();
            foreach (var question in questions)
            {
                // The overseer asks: the question climbs from Dragon's level, and only one no level answers reaches the person
                var outcome = await Chain.AskAsync(new ChainQuestion(projectId, null, QuestionLevel.Overseer, question));
                var decision = new PendingDecision
                {
                    ProjectId = projectId,
                    TaskId = "",
                    Disposition = EscalationDisposition.HumanDecisionRequired,
                    Source = PendingDecisionSource.AskHuman,
                    Question = Drake.WithNote(question, outcome.PersonNote).ToJson(),
                    Path = outcome.Path.ToList()
                };
                if (!outcome.ReachesPerson)
                {
                    // Answered on the way: stored answered, so the analysis re-runs with it; the person gets it for
                    // information, to keep or overturn (TASK-208, D21)
                    decision.Resolution = outcome.Answer!.Answer;
                    decision.ResolutionKind = PendingDecisionResolution.Answered;
                    decision.ResolvedAt = DateTime.UtcNow;
                    decision.AnsweredBy = outcome.AnsweredBy;
                    decision.AnswerReason = outcome.Answer.Reason;
                    decision.AgentAnswer = outcome.Answer.Answer;
                }
                await _pendingDecisions!.CreateAsync(decision);
                asked.Add(decision);
                if (!outcome.ReachesPerson)
                {
                    await Chain.DeliverAnswerAsync(new ChainQuestion(projectId, null, QuestionLevel.Overseer, question),
                        outcome.Path, decision.Resolution!, outcome.AnsweredBy);
                }
                try
                {
                    OnDecisionRequired?.Invoke(projectName, decision);
                }
                catch (Exception ex)
                {
                    _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Decision notification failed for {DecisionId}", decision.Id);
                }
            }
            return asked;
        }

        /// <summary>
        /// Answers a pending decision through whichever of the project's Drakes holds its task. With none alive, the
        /// answer is stored and the Drake applies it when it next starts: its reconcile runs the escalation's automatic
        /// route for "Handle it automatically" and unparks the task. Returns what became of the answer, as
        /// <see cref="Drake.ResolvePendingDecisionAsync"/> does.
        /// </summary>
        /// <summary>
        /// Re-runs a project's analysis after the person overturned an answer to one of its questions (TASK-208): returns
        /// null when the analysis was restarted (no task had started), else how many tasks had started (nothing redone).
        /// Set by <c>ProjectService</c>; unset, the overturn is only recorded.
        /// </summary>
        public Func<string, Task<int?>>? ReanalyzeAfterOverturn { get; set; }

        /// <summary>
        /// The person keeps or overturns an answer an agent gave instead of them (TASK-208, FEATURE-078 D21): "Keep the
        /// agent's answer" (or the agent's own answer) keeps it; any other answer its question accepts overturns it. An
        /// overturn on a task reopens the task with its plan revised (<see cref="Drake.ApplyOverturnAsync"/>; with no
        /// Drake holding it, the task is reopened in its file and its Drake revises the plan before the next run). An
        /// overturn on the project re-runs the analysis when no task has started, else is recorded for every later run.
        /// Either way the person's answer goes back down the path the question climbed, and the card is retired.
        /// </summary>
        public async Task<AgentAnswerReviewResult> ReviewAgentAnswerAsync(string projectId, string decisionId, string answer)
        {
            if (_pendingDecisions == null)
                return AgentAnswerReviewResult.NotFound;
            var decision = await _pendingDecisions.GetByIdAsync(decisionId);
            if (decision == null || decision.ProjectId != projectId)
                return AgentAnswerReviewResult.NotFound;
            if (!decision.AwaitsReview)
                return AgentAnswerReviewResult.AlreadyResolved;
            if (!AgentAnswerReview.Read(decision, answer, out var keep, out var overturnWith))
                return AgentAnswerReviewResult.InvalidAnswer;

            var at = DateTime.UtcNow;
            if (!await _pendingDecisions.ReviewAsync(decisionId, keep ? null : overturnWith, at))
                return AgentAnswerReviewResult.AlreadyResolved;
            decision = await _pendingDecisions.GetByIdAsync(decisionId) ?? decision;
            RaiseResolved(projectId, decision);
            if (keep)
                return new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.Kept);

            if (AskHumanQuestion.TryParse(decision) is { } question)
            {
                var task = decision.TaskId.Length == 0 ? null : decision.TaskId;
                await Chain.DeliverAnswerAsync(new ChainQuestion(projectId, task, task == null ? QuestionLevel.Overseer : QuestionLevel.Worker, question, Overturned: true),
                    decision.Path, overturnWith, QuestionLevel.Person);
            }

            if (decision.TaskId.Length == 0)
            {
                var started = ReanalyzeAfterOverturn == null ? 0 : await ReanalyzeAfterOverturn(projectId);
                return started == null
                    ? new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.Reanalyzing)
                    : new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.Recorded, started.Value);
            }

            foreach (var drake in GetDrakesByProject(projectId))
            {
                if (await drake.ApplyOverturnAsync(decision))
                {
                    if (drake.GetAllTasks().FirstOrDefault(t => t.Id == decision.TaskId)?.Status == TaskStatus.Cancelled)
                        return new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.TaskCancelled);
                    ReopenFinishedProject(projectId);
                    return new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.TaskReopened);
                }
            }
            if (!await ReopenTaskWithoutDrakeAsync(projectId, decision.TaskId))
                return new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.TaskCancelled);
            ReopenFinishedProject(projectId);
            return new AgentAnswerReviewResult(DecisionAnswerResult.Resolved, AgentAnswerReviewOutcome.TaskReopened);
        }

        /// <summary>
        /// Reopens a task no Drake holds, in its file and the store (as a retry does); its Drake revises the plan when it
        /// next summons a Kobold for it (TASK-208). False for a cancelled task, which stays cancelled (TASK-393).
        /// </summary>
        private async Task<bool> ReopenTaskWithoutDrakeAsync(string projectId, string taskId)
        {
            var project = _projectRepository?.GetById(projectId);
            foreach (var filePath in project?.Paths.TaskFiles.Values ?? Enumerable.Empty<string>())
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(filePath);
                var task = tracker.GetTaskById(taskId);
                if (task == null)
                    continue;
                if (task.Status == TaskStatus.Cancelled)
                    return false;
                if (task.Status == TaskStatus.Unassigned || TaskLifecycle.IsParked(task.Status))
                    return true;
                tracker.Repository = _taskRepository;
                tracker.Logger = _loggerFactory?.CreateLogger<TaskTracker>();
                tracker.ProjectId = projectId;
                tracker.AreaName = ExtractAreaName(filePath);
                tracker.UpdateTask(task, TaskStatus.Unassigned);
                tracker.ClearError(task);
                await tracker.SaveToFileAsync(filePath);
                await AfterTasksSavedAsync(projectId); // a change made outside a Drake
                break;
            }
            if (_taskRepository != null && await _taskRepository.GetByIdAsync(taskId) is { } row
                && row.Status != TaskStatus.Unassigned && !TaskLifecycle.IsParked(row.Status))
                await _taskRepository.SetStatusAsync(taskId, TaskStatus.Unassigned);
            return true;
        }

        private void RaiseResolved(string projectId, PendingDecision decision)
        {
            try
            {
                var projectName = _projectRepository?.GetById(projectId)?.Name ?? projectId;
                OnDecisionResolved?.Invoke(projectName, decision);
            }
            catch (Exception ex)
            {
                _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Decision notification failed for {DecisionId}", decision.Id);
            }
        }

        public async Task<DecisionAnswerResult> ResolvePendingDecisionAsync(string projectId, string decisionId, string answer)
        {
            var result = await ResolveAnswerAsync(projectId, decisionId, answer);
            if (result == DecisionAnswerResult.Resolved && _pendingDecisions != null
                && await _pendingDecisions.GetByIdAsync(decisionId) is { Path.Count: > 0 } decision
                && AskHumanQuestion.TryParse(decision) is { } question)
            {
                // The person's answer goes back down the path the question climbed (TASK-201, D24)
                var askedBy = decision.TaskId.Length == 0 ? QuestionLevel.Overseer : QuestionLevel.Worker;
                await Chain.DeliverAnswerAsync(new ChainQuestion(projectId, decision.TaskId.Length == 0 ? null : decision.TaskId, askedBy, question),
                    decision.Path, decision.Resolution ?? answer, QuestionLevel.Person);
            }
            return result;
        }

        private async Task<DecisionAnswerResult> ResolveAnswerAsync(string projectId, string decisionId, string answer)
        {
            foreach (var drake in GetDrakesByProject(projectId))
            {
                var result = await drake.ResolvePendingDecisionAsync(decisionId, answer);
                if (result != DecisionAnswerResult.NotFound)
                    return result;
            }

            if (_pendingDecisions == null)
                return DecisionAnswerResult.NotFound;
            var decision = await _pendingDecisions.GetByIdAsync(decisionId);
            if (decision == null || decision.ProjectId != projectId)
                return DecisionAnswerResult.NotFound;
            if (decision.IsResolved)
                return DecisionAnswerResult.AlreadyResolved;
            if (!PendingDecisionNotification.AcceptsAnswer(decision, answer, out answer))
                return DecisionAnswerResult.InvalidAnswer;
            var at = DateTime.UtcNow;
            if (!await _pendingDecisions.ResolveAsync(decisionId, PendingDecisionResolution.Answered, answer, at))
                return DecisionAnswerResult.AlreadyResolved;

            decision.Resolution = answer;
            decision.ResolutionKind = PendingDecisionResolution.Answered;
            decision.ResolvedAt = at;
            try
            {
                var projectName = _projectRepository?.GetById(projectId)?.Name ?? projectId;
                OnDecisionResolved?.Invoke(projectName, decision);
            }
            catch (Exception ex)
            {
                _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Decision notification failed for {DecisionId}", decisionId);
            }
            return DecisionAnswerResult.Resolved;
        }

        /// <summary>
        /// Gets all Drakes associated with a specific project (simple list without names)
        /// </summary>
        /// <param name="projectId">Project identifier</param>
        /// <returns>List of Drake instances</returns>
        public List<Drake> GetDrakesByProject(string projectId)
        {
            lock (_lock)
            {
                return _drakeProjectIds
                    .Where(kvp => kvp.Value == projectId)
                    .Select(kvp => _drakes[kvp.Key])
                    .ToList();
            }
        }

        /// <summary>
        /// Removes a Drake, then flushes its pending task-file save and closes it (TASK-292, CR-21): its save loop used to
        /// run on, and a late debounced save could write over the file its successor had loaded. One held by a run started
        /// directly stays, and false is returned (TASK-384).
        /// </summary>
        public async Task<bool> RemoveDrakeAsync(string drakeName)
        {
            Drake? drake;
            lock (_lock)
            {
                if (_drakeHolds.ContainsKey(drakeName))
                    return false;
                _drakeProjectIds.Remove(drakeName);
                _workSlotHolders.Remove(drakeName);
                if (!_drakes.Remove(drakeName, out drake))
                    return false;
            }

            await drake.FlushAndCloseAsync();
            return true;
        }

        /// <summary>
        /// Removes all Drakes associated with a specific project.
        /// Used when retrying analysis or cancelling a project.
        /// </summary>
        /// <param name="projectId">Project identifier</param>
        /// <returns>Number of Drakes removed</returns>
        public int RemoveAllDrakesForProject(string projectId)
        {
            lock (_lock)
            {
                var drakeNames = _drakeProjectIds
                    .Where(kvp => kvp.Value == projectId)
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var drakeName in drakeNames)
                {
                    _drakeProjectIds.Remove(drakeName);
                    _workSlotHolders.Remove(drakeName);
                    // The project is being reset, so its tasks are not written back; closing refuses any later write
                    // at once, before the first await (TASK-292)
                    if (_drakes.Remove(drakeName, out var drake))
                        _ = drake.CloseWithoutSavingAsync();
                }

                return drakeNames.Count;
            }
        }

        /// <summary>
        /// Gets the total number of Drakes
        /// </summary>
        public int TotalDrakes
        {
            get
            {
                lock (_lock)
                {
                    return _drakes.Count;
                }
            }
        }

        /// <summary>
        /// Resolves the workspace path for a project.
        /// For existing projects, uses the original source path.
        /// For new projects, derives workspace from task file path.
        /// </summary>
        private string? ResolveWorkspaceForProject(string? projectId, string taskFilePath)
        {
            if (_projectRepository != null && !string.IsNullOrEmpty(projectId))
            {
                var project = _projectRepository.GetById(projectId);
                if (project?.Metadata.TryGetValue("IsExistingProject", out var isExisting) == true &&
                    isExisting == "true" &&
                    project.Metadata.TryGetValue("SourcePath", out var sourcePath) == true &&
                    Directory.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }

            // Default: derive workspace from task file path
            var taskFolder = Path.GetDirectoryName(taskFilePath);
            var projectFolder = !string.IsNullOrEmpty(taskFolder) ? Path.GetDirectoryName(taskFolder) : null;
            return !string.IsNullOrEmpty(projectFolder) ? Path.Combine(projectFolder, "workspace") : null;
        }

        /// <summary>
        /// Loads tasks from a markdown file into the task tracker.
        /// Parses the markdown table format to restore task state after restarts.
        /// </summary>
        private void LoadTasksFromFile(TaskTracker taskTracker, string filePath)
        {
            var tasksLoaded = taskTracker.LoadFromFile(filePath);

            if (tasksLoaded > 0)
            {
                var logger = _loggerFactory?.CreateLogger<DrakeFactory>();
                logger?.LogInformation(
                    "📂 Loaded {Count} task(s) from {FilePath}",
                    tasksLoaded,
                    Path.GetFileName(filePath));
            }
        }

        /// <summary>
        /// Puts a failed task back to Unassigned so it runs again (TASK-153), wherever it lives: in a Drake of the project
        /// (the task's Kobold is let go and the task file saved), else in its task file (the store row follows), else
        /// only in the task store. A Drake's tracker and its task file are what Drake works from; resetting just the
        /// store row, as the REST retry once did, left the task Failed for Drake, which saved Failed back over it.
        /// </summary>
        public async Task<TaskRetry> RetryFailedTaskAsync(Models.Projects.Project project, string taskId)
        {
            var retry = await ResetTaskAsync(project, taskId, TaskStatus.Failed);
            return retry.Outcome == TaskRetryOutcome.Retried
                ? retry with { ReopenedFrom = ReopenFinishedProject(project.Id) }
                : retry;
        }

        /// <summary>
        /// Puts a project whose tasks were all finished (AwaitingVerification, Verified, Completed or Failed) back to
        /// InProgress, so Drake runs a task retried in it (TASK-196): Drake only works Analyzed and InProgress projects.
        /// When the task is done the project goes through verification again. Returns the status it was reopened from,
        /// or null when it was still being worked or is unknown.
        /// </summary>
        public Models.Projects.ProjectStatus? ReopenFinishedProject(string projectId)
        {
            var stored = _projectRepository?.GetById(projectId);
            if (stored is not { Status: Models.Projects.ProjectStatus.AwaitingVerification or Models.Projects.ProjectStatus.Verified
                    or Models.Projects.ProjectStatus.Completed or Models.Projects.ProjectStatus.Failed })
                return null;

            var was = stored.Status;
            stored.Status = Models.Projects.ProjectStatus.InProgress;
            // A verification still going is no longer this project's (TASK-385)
            stored.VerificationStartedAt = null;
            if (stored.VerificationStatus == Models.Projects.VerificationStatus.InProgress)
                stored.VerificationStatus = Models.Projects.VerificationStatus.NotStarted;
            _projectRepository!.Update(stored);
            _loggerFactory?.CreateLogger<DrakeFactory>().LogInformation("Project {ProjectId} reopened from {Status} to InProgress for a retried task", projectId, was);
            return was;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PlanLocks = new();

        /// <summary>
        /// Called after a project's plan is rendered (TASK-213): <see cref="ProjectService"/> brings the project's lifecycle
        /// layer up to date (its features and conventions follow the work).
        /// </summary>
        public Func<Models.Projects.Project, Task>? AfterPlanRendered { get; set; }

        /// <summary>What follows a save of a project's tasks: its features' status (TASK-351), then its plan, which shows it.</summary>
        private async Task AfterTasksSavedAsync(string projectId)
        {
            try { await UpdateFeatureProgressAsync(projectId); }
            catch (Exception ex) { _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Could not update the features' status of project {ProjectId}", projectId); }
            await RenderPlanQuietlyAsync(projectId);
        }

        /// <summary>
        /// Brings the features' status in the specification's features file up to the project's tasks (TASK-351,
        /// <see cref="FeatureProgress"/>), and says when a feature's branch is ready to merge or no longer is. Told from the
        /// saved task files of every area, so a feature whose tasks lie in several completes with the last of them, whichever
        /// Drake saves it. While an area's file is missing or cannot be read nothing changes: its tasks are unknown.
        /// </summary>
        public async Task UpdateFeatureProgressAsync(string projectId)
        {
            var project = _projectRepository?.GetById(projectId);
            if (project is null || project.Paths.TaskFiles.Count == 0 || string.IsNullOrEmpty(project.Paths.Specification))
                return;
            var folder = Path.GetDirectoryName(project.Paths.Specification)!;
            var spec = new Models.Projects.Specification { Name = project.Name, FilePath = project.Paths.Specification, ProjectFolder = folder };
            await SpecificationService.LoadFeaturesAsync(spec, folder);
            if (await FeatureChangesAsync(project, spec) is not { Count: > 0 })
                return;

            // Read again alone on the project, so an edit of the features meanwhile is kept
            var changes = await SpecificationService.EditAsync(spec, async () =>
            {
                var found = await FeatureChangesAsync(project, spec);
                var applied = found.Select(c => (c.Feature, Before: c.Feature.Status, c.Status)).ToList();
                foreach (var (feature, _, status) in applied)
                {
                    feature.Status = status;
                    feature.UpdatedAt = DateTime.UtcNow;
                }
                if (applied.Count > 0)
                    await SpecificationService.PersistFeaturesAsync(spec);
                return applied;
            });

            var logger = _loggerFactory?.CreateLogger<DrakeFactory>();
            foreach (var (feature, before, status) in changes)
            {
                logger?.LogInformation("Feature '{Feature}' of project {Project} is {Status}", feature.Name, project.Name, status);
                if (string.IsNullOrEmpty(feature.GitBranch))
                    continue;
                if (before == FeatureStatus.Completed)
                    OnFeatureBranchReopened?.Invoke(project.Name, feature.GitBranch);
                // A branch merged and deleted before its feature was seen complete has nothing left to merge
                else if (status == FeatureStatus.Completed && await BranchExistsAsync(project, folder, feature.GitBranch))
                    OnFeatureBranchReady?.Invoke(project.Name, feature.Name, feature.GitBranch);
            }
        }

        private async Task<List<(Feature Feature, FeatureStatus Status)>> FeatureChangesAsync(
            Models.Projects.Project project, Models.Projects.Specification spec)
        {
            var committing = GetDrakesForProject(project.Id).SelectMany(d => d.Drake._committingTasks.Keys).ToHashSet();
            var tasks = new List<TaskRecord>();
            foreach (var file in project.Paths.TaskFiles.Values)
            {
                var tracker = new TaskTracker();
                if (!File.Exists(file) && !File.Exists(Path.ChangeExtension(file, ".json")))
                    return [];
                try { await tracker.LoadFromFileAsync(file); }
                catch (TaskFileUnreadableException) { return []; }
                tasks.AddRange(tracker.GetAllTasks());
            }
            foreach (var task in tasks.Where(t => committing.Contains(t.Id)))
                task.Status = TaskStatus.Working;
            return FeatureProgress.Changes(spec.Features, tasks);
        }

        private async Task<bool> BranchExistsAsync(Models.Projects.Project project, string folder, string branch)
        {
            if (_gitService == null)
                return true;
            var repository = project.Metadata.TryGetValue("IsExistingProject", out var imported) && imported == "true"
                && project.Metadata.TryGetValue("SourcePath", out var source) && Directory.Exists(source) ? source : folder;
            return await _gitService.HasBranchAsync(repository, branch);
        }

        /// <summary><see cref="RenderPlanAsync"/>, its failure logged rather than failing the change that triggered it.</summary>
        private async Task RenderPlanQuietlyAsync(string projectId)
        {
            try { await RenderPlanAsync(projectId); }
            catch (Exception ex) { _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "Could not render the plan of project {ProjectId}", projectId); }
        }

        /// <summary>
        /// Renders a project's plan in the lifecycle layout (TASK-212, <see cref="ProjectPlanRenderer"/>) from its area task
        /// files and its specification's features, when its lifecycle layer is on. One rendering of a project at a time.
        /// </summary>
        public async Task RenderPlanAsync(string projectId)
        {
            var project = _projectRepository?.GetById(projectId);
            if (project is not { LifecycleEnabled: true } || project.Paths.TaskFiles.Count == 0)
                return;
            var gate = PlanLocks.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                var tasks = new List<(string Area, TaskRecord Task)>();
                foreach (var (area, file) in project.Paths.TaskFiles)
                {
                    var tracker = new TaskTracker();
                    tracker.LoadFromFile(file);
                    tasks.AddRange(tracker.GetAllTasks().Select(t => (area, t)));
                }
                var spec = new Models.Projects.Specification();
                var specFolder = Path.GetDirectoryName(project.Paths.Specification ?? "") ?? "";
                await SpecificationService.LoadFeaturesAsync(spec, specFolder);
                // The project folder holds tasks/ (the area files' folder)
                var projectFolder = Path.GetDirectoryName(Path.GetDirectoryName(project.Paths.TaskFiles.Values.First())!)!;
                await ProjectPlanRenderer.RenderAsync(projectFolder, project.Name, spec.Features, tasks);
            }
            catch (ProjectFileUnreadableException ex)
            {
                // The plan stays as rendered; the layer's refresh below shows the error on the project (TASK-343)
                _loggerFactory?.CreateLogger<DrakeFactory>().LogWarning(ex, "The plan of project {ProjectId} was not rendered", projectId);
            }
            finally { gate.Release(); }
            if (AfterPlanRendered != null)
                await AfterPlanRendered(project);
        }

        /// <summary>
        /// Cancels a task wherever it lives (TASK-210), like <see cref="RetryFailedTaskAsync"/>: through the project's Drake
        /// that holds it, else in its task file, else only in the task store.
        /// </summary>
        public async Task<TaskCancel> CancelTaskAsync(Models.Projects.Project project, string taskId, string? reason)
        {
            foreach (var (drake, _) in GetDrakesForProject(project.Id))
                if (drake.GetAllTasks().Any(t => t.Id == taskId))
                    return await drake.CancelTaskAsync(taskId, reason);

            var message = string.IsNullOrWhiteSpace(reason) ? "Cancelled" : $"Cancelled: {reason.Trim()}";
            static bool Cancellable(TaskStatus status) =>
                status is not (TaskStatus.Done or TaskStatus.Cancelled) && !TaskLifecycle.IsParked(status);
            foreach (var filePath in project.Paths.TaskFiles.Values)
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(filePath);
                var task = tracker.GetTaskById(taskId);
                if (task == null)
                    continue;
                if (!Cancellable(task.Status))
                    return new TaskCancel(TaskCancelOutcome.NotCancellable, task.Status);
                // Attached after loading, so the load adds no rows and only this change reaches the store
                tracker.Repository = _taskRepository;
                tracker.Logger = _loggerFactory?.CreateLogger<TaskTracker>();
                tracker.ProjectId = project.Id;
                tracker.AreaName = ExtractAreaName(filePath);
                tracker.UpdateTask(task, TaskStatus.Cancelled);
                tracker.SetError(task, message);
                await tracker.SaveToFileAsync(filePath);
                await AfterTasksSavedAsync(project.Id); // a change made outside a Drake
                if (_taskRepository != null)
                {
                    // The message first: SetErrorAsync also marks a row Failed
                    await _taskRepository.SetErrorAsync(taskId, message);
                    await _taskRepository.SetStatusAsync(taskId, TaskStatus.Cancelled);
                }
                return new TaskCancel(TaskCancelOutcome.Cancelled, TaskStatus.Cancelled);
            }

            var row = _taskRepository == null ? null : await _taskRepository.GetByIdAsync(taskId);
            if (row == null || row.ProjectId != project.Id)
                return new TaskCancel(TaskCancelOutcome.NotFound, null);
            if (!Cancellable(row.Status))
                return new TaskCancel(TaskCancelOutcome.NotCancellable, row.Status);
            await _taskRepository!.SetErrorAsync(taskId, message); // before the status: it also marks a row Failed
            await _taskRepository.SetStatusAsync(taskId, TaskStatus.Cancelled);
            return new TaskCancel(TaskCancelOutcome.Cancelled, TaskStatus.Cancelled);
        }

        /// <summary>Puts a blocked task back to Unassigned wherever it lives, like a retry (TASK-398). Returns whether it was blocked.</summary>
        public async Task<bool> ResetBlockedTaskAsync(Models.Projects.Project project, string taskId) =>
            (await ResetTaskAsync(project, taskId, TaskStatus.BlockedByFailure)).Outcome == TaskRetryOutcome.Retried;

        private async Task<TaskRetry> ResetTaskAsync(Models.Projects.Project project, string taskId, TaskStatus from)
        {
            foreach (var (drake, _) in GetDrakesForProject(project.Id))
            {
                var task = drake.GetAllTasks().FirstOrDefault(t => t.Id == taskId);
                if (task == null)
                    continue;
                if (task.Status != from)
                    return new TaskRetry(TaskRetryOutcome.NotFailed, task.Status);
                drake.UpdateTask(task, TaskStatus.Unassigned); // clears the error and queues the file save
                var kobold = drake.GetKoboldForTask(taskId);
                if (kobold != null)
                    drake.UnsummonKobold(kobold.Id);
                await drake.UpdateTasksFileAsync();
                return new TaskRetry(TaskRetryOutcome.Retried, TaskStatus.Unassigned);
            }

            foreach (var filePath in project.Paths.TaskFiles.Values)
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(filePath);
                var task = tracker.GetTaskById(taskId);
                if (task == null)
                    continue;
                if (task.Status != from)
                    return new TaskRetry(TaskRetryOutcome.NotFailed, task.Status);
                // Attached after loading, so the load adds no rows and only this change reaches the store.
                tracker.Repository = _taskRepository;
                tracker.Logger = _loggerFactory?.CreateLogger<TaskTracker>();
                tracker.ProjectId = project.Id;
                tracker.AreaName = ExtractAreaName(filePath);
                tracker.UpdateTask(task, TaskStatus.Unassigned);
                tracker.ClearError(task);
                await tracker.SaveToFileAsync(filePath);
                await AfterTasksSavedAsync(project.Id); // a change made outside a Drake
                if (_taskRepository != null)
                {
                    await _taskRepository.ClearErrorAsync(taskId);
                    await _taskRepository.SetStatusAsync(taskId, TaskStatus.Unassigned);
                }
                return new TaskRetry(TaskRetryOutcome.Retried, TaskStatus.Unassigned);
            }

            var row = _taskRepository == null ? null : await _taskRepository.GetByIdAsync(taskId);
            if (row == null || row.ProjectId != project.Id)
                return new TaskRetry(TaskRetryOutcome.NotFound, null);
            if (row.Status != from)
                return new TaskRetry(TaskRetryOutcome.NotFailed, row.Status);
            await _taskRepository!.ClearErrorAsync(taskId);
            await _taskRepository.SetStatusAsync(taskId, TaskStatus.Unassigned);
            return new TaskRetry(TaskRetryOutcome.Retried, TaskStatus.Unassigned);
        }

        /// <summary>
        /// Sets a task's priority wherever it lives (TASK-154), like <see cref="RetryFailedTaskAsync"/>: in a Drake of the
        /// project (its task file saved), else in its task file, else only in the task store; the store row is updated
        /// before this returns, so a read right after sees it. A Done task is left alone.
        /// </summary>
        public async Task<TaskPriorityChange> SetTaskPriorityAsync(Models.Projects.Project project, string taskId, TaskPriority priority)
        {
            foreach (var (drake, _) in GetDrakesForProject(project.Id))
            {
                var task = drake.GetAllTasks().FirstOrDefault(t => t.Id == taskId);
                if (task == null)
                    continue;
                if (task.Status == TaskStatus.Done)
                    return new(TaskPriorityOutcome.AlreadyDone, task, task.Priority);
                var previous = task.Priority;
                drake.SetTaskPriority(task, priority);
                await drake.UpdateTasksFileAsync();
                await SetStoredPriorityAsync(taskId, priority);
                return new(TaskPriorityOutcome.Set, task, previous);
            }

            foreach (var filePath in project.Paths.TaskFiles.Values)
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(filePath);
                var task = tracker.GetTaskById(taskId);
                if (task == null)
                    continue;
                if (task.Status == TaskStatus.Done)
                    return new(TaskPriorityOutcome.AlreadyDone, task, task.Priority);
                var previous = task.Priority;
                tracker.SetPriority(task, priority);
                await tracker.SaveToFileAsync(filePath);
                await AfterTasksSavedAsync(project.Id); // a change made outside a Drake
                await SetStoredPriorityAsync(taskId, priority);
                return new(TaskPriorityOutcome.Set, task, previous);
            }

            var row = _taskRepository == null ? null : await _taskRepository.GetByIdAsync(taskId);
            if (row == null || row.ProjectId != project.Id)
                return new(TaskPriorityOutcome.NotFound);
            if (row.Status == TaskStatus.Done)
                return new(TaskPriorityOutcome.AlreadyDone, row, row.Priority);
            var before = row.Priority;
            row.Priority = priority;
            await _taskRepository!.UpdateTaskAsync(row);
            return new(TaskPriorityOutcome.Set, row, before);
        }

        private async Task SetStoredPriorityAsync(string taskId, TaskPriority priority)
        {
            if (_taskRepository == null)
                return;
            var row = await _taskRepository.GetByIdAsync(taskId);
            if (row == null || row.Priority == priority)
                return;
            row.Priority = priority;
            await _taskRepository.UpdateTaskAsync(row);
        }

        /// <summary>
        /// Extracts the area name from a task file path.
        /// e.g., "C:\projects\myapp\tasks\frontend-tasks.md" → "frontend"
        /// </summary>
        private static string? ExtractAreaName(string taskFilePath)
        {
            var fileName = Path.GetFileNameWithoutExtension(taskFilePath);
            // Remove "-tasks" suffix if present
            if (fileName.EndsWith("-tasks", StringComparison.OrdinalIgnoreCase))
            {
                return fileName[..^6];
            }
            return fileName;
        }
    }
}
