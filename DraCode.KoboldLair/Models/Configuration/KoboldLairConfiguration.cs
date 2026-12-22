using Birko.AI.Resilience.Configuration;

namespace DraCode.KoboldLair.Models.Configuration
{
    /// <summary>
    /// Unified configuration for KoboldLair.
    /// All provider and limit settings are defined here.
    /// </summary>
    public class KoboldLairConfiguration
    {
        /// <summary>
        /// List of available LLM providers
        /// </summary>
        public List<ProviderConfig> Providers { get; set; } = new();

        /// <summary>
        /// Default provider name used for all agents unless overridden
        /// </summary>
        public string DefaultProvider { get; set; } = "openai";

        /// <summary>
        /// Default parallel execution limits for agents
        /// </summary>
        public AgentLimits Limits { get; set; } = new();

        /// <summary>
        /// Path for storing projects. Defaults to current working directory + "./projects"
        /// </summary>
        public string ProjectsPath { get; set; } = "./projects";

        /// <summary>
        /// Configuration for Kobold implementation planning
        /// </summary>
        public PlanningConfiguration Planning { get; set; } = new();

        /// <summary>
        /// Configuration for Kobold self-reflection and escalation
        /// </summary>
        public ReflectionConfiguration Reflection { get; set; } = new();

        /// <summary>
        /// The whole-task acceptance check (TASK-025). The same <c>KoboldLair:Verification</c> section also holds the
        /// toolchain verification settings that <c>WyvernVerificationService</c> reads on its own.
        /// </summary>
        public VerificationConfiguration Verification { get; set; } = new();

        /// <summary>How a project's commands are bounded (TASK-245).</summary>
        public CommandSecurityConfiguration Security { get; set; } = new();

        /// <summary>
        /// Configuration for agent iteration limits
        /// </summary>
        public IterationLimits Iterations { get; set; } = new();

        /// <summary>
        /// Configuration for message queue-based task dispatch
        /// </summary>
        public MessagingConfiguration Messaging { get; set; } = new();

        /// <summary>
        /// Configuration for per-provider rate limiting
        /// </summary>
        public RateLimitConfiguration RateLimiting { get; set; } = new();

        /// <summary>
        /// Configuration for LLM cost tracking and budgeting
        /// </summary>
        public CostTrackingConfiguration CostTracking { get; set; } = new();

        /// <summary>
        /// The server-wide decision-gate default (TASK-023): each knob a project leaves unset is taken from here; unset
        /// here too is the behaviour before TASK-023.
        /// </summary>
        public DraCode.KoboldLair.Models.Projects.DecisionGatePolicy DecisionGate { get; set; } = new();
    }

    /// <summary>
    /// Default parallel execution limits for agents.
    /// Used for a project the project repository does not know; a known project's stored AgentsConfig limit wins.
    /// </summary>
    public class AgentLimits
    {
        public int MaxParallelKobolds { get; set; } = 1;
        public int MaxParallelDrakes { get; set; } = 1;
        public int MaxParallelWyrms { get; set; } = 1;
        public int MaxParallelWyverns { get; set; } = 1;

        /// <summary>
        /// Default parallel limit for an agent type (kobold-planner is always 1)
        /// </summary>
        public int GetDefaultMaxParallel(string agentType) => agentType.ToLowerInvariant() switch
        {
            "wyrm" => MaxParallelWyrms,
            "wyvern" => MaxParallelWyverns,
            "drake" => MaxParallelDrakes,
            "kobold" => MaxParallelKobolds,
            _ => 1
        };

        /// <summary>
        /// Interval in seconds between Drake monitoring runs (default: 60)
        /// </summary>
        public int MonitoringIntervalSeconds { get; set; } = 60;

        /// <summary>
        /// Timeout in minutes before a working Kobold is considered stuck (default: 30)
        /// </summary>
        public int StuckKoboldTimeoutMinutes { get; set; } = 30;

        /// <summary>
        /// Maximum concurrent Dragon requests to process (default: 5)
        /// </summary>
        public int MaxConcurrentDragonRequests { get; set; } = 5;

        /// <summary>
        /// How long a Dragon reply may run before it is stopped and the person told so (TASK-249). Default 600 (10
        /// minutes), long enough for a council delegation on a slow local model; 0 means no limit.
        /// </summary>
        public int DragonRequestTimeoutSeconds { get; set; } = 600;

        /// <summary>
        /// The context window, in tokens, assumed for a Kobold's model when neither its stored model nor its provider names
        /// one (TASK-327): the conversation sent on each call is cut to fit it (<see cref="Services.ConversationBudget"/>).
        /// Default 131,072, what the configured hosted models take at least; give a smaller local model its own window.
        /// 0 sends the whole conversation for such a model.
        /// </summary>
        public int DefaultContextWindowTokens { get; set; } = 131_072;
    }

    /// <summary>
    /// Configuration for Kobold implementation planning.
    /// Plans enable resumability and visibility of task execution.
    /// </summary>
    public class PlanningConfiguration
    {
        /// <summary>
        /// Whether implementation planning is enabled (default: true)
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Provider to use for the planner agent (null uses default Kobold provider)
        /// </summary>
        public string? PlannerProvider { get; set; }

        /// <summary>
        /// Model to use for the planner agent (null uses provider default)
        /// </summary>
        public string? PlannerModel { get; set; }

        /// <summary>
        /// Maximum iterations for plan generation (default: 5)
        /// </summary>
        public int MaxPlanningIterations { get; set; } = 5;

        /// <summary>
        /// The turns a plan step is allowed (default: 10), its <c>reflect</c> (every third turn) and
        /// <c>update_plan_step</c> turns included. A plan run gets <c>Iterations:MaxKoboldIterations</c>, or this many
        /// turns a step when the plan is longer than that covers (TASK-302). Set on each Kobold's agent options.
        /// </summary>
        public int IterationsPerStep { get; set; } = 10;

        /// <summary>
        /// Whether to save plan progress after each step (default: true)
        /// </summary>
        public bool SavePlanProgress { get; set; } = true;

        /// <summary>
        /// Whether to resume from saved plans on restart (default: true)
        /// </summary>
        public bool ResumeFromPlan { get; set; } = true;

        /// <summary>
        /// When Drake revises a plan on a WrongApproach escalation, the task is told what was kept, the steps now and what
        /// not to retry: before the running Kobold's next model call, or in the next run's prompt (TASK-026).
        /// </summary>
        public bool ResolutionFeedback { get; set; } = true;

        /// <summary>
        /// The cross-step coherence check (TASK-028): when a step fails for good, is skipped, or completes with output a
        /// later step uses, one small call on the planner's model checks the later steps and revises those that no longer
        /// hold. Off by default until measured for thrash.
        /// </summary>
        public bool CoherenceCheck { get; set; }

        /// <summary>
        /// Handoff notes (TASK-274): when a task is done, one short call on the planner's model writes what the tasks that
        /// depend on it should know (its interface, choices, what is unfinished, what not to redo); they read it in their
        /// dependency context. On by default.
        /// </summary>
        public bool HandoffNotes { get; set; } = true;

        /// <summary>
        /// Whether to use enhanced execution with automatic step completion detection and auto-advancement (Phase 2).
        /// When enabled, Kobolds automatically detect completed steps even if agent doesn't explicitly mark them.
        /// (default: true)
        /// </summary>
        public bool UseEnhancedExecution { get; set; } = true;

        /// <summary>
        /// Phase 3: Whether to use progressive detail reveal to reduce token usage for large plans.
        /// When enabled, only shows full details for current step, medium details for next steps, and summary for remaining.
        /// (default: true)
        /// </summary>
        public bool UseProgressiveDetailReveal { get; set; } = true;

        /// <summary>
        /// Phase 3: Number of upcoming steps to show medium details for (title + description).
        /// Steps beyond this get summary only (title + status). (default: 2)
        /// </summary>
        public int MediumDetailStepCount { get; set; } = 2;

        /// <summary>
        /// Phase 4: Execution mode for Kobold task execution.
        /// multi-step: Execute all steps in sequence (default)
        /// single-step: Execute one step at a time with confirmation
        /// parallel: Execute independent steps in parallel (experimental)
        /// </summary>
        public string ExecutionMode { get; set; } = "multi-step";

        /// <summary>
        /// Phase 4: Whether to allow agents to suggest plan modifications during execution.
        /// (default: false for safety)
        /// </summary>
        public bool AllowPlanModifications { get; set; } = false;

        /// <summary>
        /// Phase 4: Whether to automatically approve agent-suggested plan modifications.
        /// If false, modifications require manual approval. Only applies if AllowPlanModifications is true.
        /// (default: false for safety)
        /// </summary>
        public bool AutoApproveModifications { get; set; } = false;

        /// <summary>
        /// Phase 4: Maximum number of steps to execute in parallel when ExecutionMode is "parallel".
        /// Limited by project's MaxParallelKobolds. (default: 3)
        /// </summary>
        public int MaxParallelSteps { get; set; } = 3;

        /// <summary>
        /// Whether to filter file structure by plan requirements to reduce context size.
        /// When enabled, only files mentioned in the plan (plus related files) are included.
        /// (default: true)
        /// </summary>
        public bool FilterFilesByPlan { get; set; } = true;

        /// <summary>
        /// Debounce interval in milliseconds for saving plan updates.
        /// Rapid plan updates within this window are coalesced into a single write operation.
        /// This significantly reduces I/O during parallel Kobold execution.
        /// (default: 2500ms = 2.5 seconds)
        /// </summary>
        public int PlanSaveDebounceIntervalMs { get; set; } = 2500;
    }

    /// <summary>
    /// Configuration for agent execution iteration limits.
    /// Controls how many iterations each agent type can perform per work session.
    /// </summary>
    public class IterationLimits
    {
        /// <summary>
        /// Maximum iterations for Kobold task execution (default: 100)
        /// Increased from 30 to allow more complex tasks to complete
        /// </summary>
        public int MaxKoboldIterations { get; set; } = 100;

        /// <summary>
        /// Maximum iterations for Dragon initial requirements gathering (default: 15)
        /// </summary>
        public int MaxDragonInitialIterations { get; set; } = 15;

        /// <summary>
        /// Maximum iterations for Dragon continuation messages (default: 25)
        /// </summary>
        public int MaxDragonContinueIterations { get; set; } = 25;

        /// <summary>
        /// Maximum iterations for Wyrm task delegation (default: 8)
        /// </summary>
        public int MaxWyrmIterations { get; set; } = 8;

        /// <summary>
        /// Maximum iterations for Wyvern analysis (default: 1)
        /// </summary>
        public int MaxWyvernIterations { get; set; } = 1;

        /// <summary>
        /// Maximum iterations for sub-agents (Sage, Seeker, Sentinel, Warden) (default: 15)
        /// </summary>
        public int MaxSubAgentIterations { get; set; } = 15;
    }

    /// <summary>
    /// Configuration for Kobold self-reflection and escalation system.
    /// Controls when Kobolds escalate issues to Drake for upstream routing.
    /// </summary>
    /// <summary>The acceptance check Drake runs before a task is marked Done (TASK-025, FEATURE-031).</summary>
    public class VerificationConfiguration
    {
        /// <summary>Whether finished tasks are checked against what their description promises (default: false, D5).</summary>
        public bool TaskAcceptanceEnabled { get; set; } = false;

        /// <summary>How often a task is reopened on a failed check before it fails with a fix task (default: 2, D3).</summary>
        public int MaxAcceptanceReopens { get; set; } = 2;

        /// <summary>
        /// How many automatic attempts of any kind a task gets before it goes to a person (TASK-288): reruns after an
        /// incomplete run, reopens, fix rounds, plan revisions and refinements together (default: 8).
        /// </summary>
        public int MaxAutomaticAttempts { get; set; } = 8;
    }

    public class ReflectionConfiguration
    {
        /// <summary>
        /// Whether the reflection system is enabled (default: true)
        /// </summary>
        public bool Enabled { get; set; } = true;

        private int _escalationConfidenceThreshold = 30;
        /// <summary>
        /// Confidence percentage below which an escalation is triggered (default: 30)
        /// </summary>
        public int EscalationConfidenceThreshold
        {
            get => _escalationConfidenceThreshold;
            set => _escalationConfidenceThreshold = Math.Clamp(value, 1, 100);
        }

        private int _stallDetectionCount = 3;
        /// <summary>
        /// Number of consecutive reflections with stalled/declining progress before auto-escalation (default: 3)
        /// </summary>
        public int StallDetectionCount
        {
            get => _stallDetectionCount;
            set => _stallDetectionCount = Math.Max(1, value);
        }

        private int _monitorIntervalSeconds = 45;
        /// <summary>
        /// Interval in seconds between ReasoningMonitor checks (default: 45)
        /// </summary>
        public int MonitorIntervalSeconds
        {
            get => _monitorIntervalSeconds;
            set => _monitorIntervalSeconds = Math.Max(5, value);
        }

        private int _noProgressTimeoutMinutes = 10;
        /// <summary>
        /// Minutes of no progress before ReasoningMonitor triggers escalation (default: 10)
        /// </summary>
        public int NoProgressTimeoutMinutes
        {
            get => _noProgressTimeoutMinutes;
            set => _noProgressTimeoutMinutes = Math.Max(1, value);
        }

        private int _maxFileWriteRepetitions = 3;
        /// <summary>
        /// Number of times the same file can be written before flagging a stuck loop (default: 3)
        /// </summary>
        public int MaxFileWriteRepetitions
        {
            get => _maxFileWriteRepetitions;
            set => _maxFileWriteRepetitions = Math.Max(1, value);
        }

        /// <summary>
        /// Whether reflect and the monitor read the task's real spend (TASK-027): reflect's reply shows it, and spend at
        /// 80% or more of the budget with progress under half that share escalates <c>NeedsSplit</c> in place of the
        /// monitor's reflection-count rule. Off by default, and with cost tracking off.
        /// </summary>
        public bool SpendAware { get; set; }
    }

    /// <summary>
    /// <c>KoboldLair:Security</c> (TASK-245): with <see cref="RequireCommandSandbox"/> on, a project's command is refused
    /// where bubblewrap cannot bound it, rather than run with the clean environment only.
    /// </summary>
    public class CommandSecurityConfiguration
    {
        public bool RequireCommandSandbox { get; set; }
    }
}
