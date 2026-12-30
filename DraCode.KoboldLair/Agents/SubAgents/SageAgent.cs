using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.EventSourcing;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Agents.SubAgents
{
    /// <summary>
    /// Sage - The Lore Keeper. Handles specifications and features.
    /// Part of the Dragon Council sub-agent system.
    /// </summary>
    public class SageAgent : AgentBase
    {
        private readonly string _projectsPath;
        private readonly Dictionary<string, Specification> _specifications;
        private readonly Func<string, string>? _onSpecificationUpdated;
        private readonly Func<string, bool>? _approveProject;
        private readonly Func<string, string>? _getProjectFolder;
        private readonly Func<string, Task<string?>>? _onProjectLoaded;
        private readonly Func<string?>? _getActiveProjectName;
        private readonly SpecificationEventService? _eventService;
        private readonly Func<Specification, bool>? _lifecycleFor;
        private readonly Func<string, Task<Specification?>>? _loadSpecification;
        private readonly Func<Specification, Task>? _onLedgerChanged;
        private readonly CallerProjects? _projects;

        protected override string SystemPrompt => GetSageSystemPrompt();

        public SageAgent(
            ILlmProvider provider,
            AgentOptions? options = null,
            Dictionary<string, Specification>? specifications = null,
            Func<string, string>? onSpecificationUpdated = null,
            Func<string, bool>? approveProject = null,
            Func<string, string>? getProjectFolder = null,
            string projectsPath = "./projects",
            Func<string, Task<string?>>? onProjectLoaded = null,
            Func<string?>? getActiveProjectName = null,
            SpecificationEventService? eventService = null,
            Func<Specification, bool>? lifecycleFor = null,
            Func<Specification, Task>? onLedgerChanged = null,
            Func<string, Task<Specification?>>? loadSpecification = null,
            CallerProjects? projects = null,
            Func<string, string?, string?>? refuse = null)
            : base(provider, options)
        {
            _refuse = refuse;
            _projectsPath = projectsPath ?? "./projects";
            _specifications = specifications ?? new Dictionary<string, Specification>();
            _onSpecificationUpdated = onSpecificationUpdated;
            _approveProject = approveProject;
            _getProjectFolder = getProjectFolder;
            _onProjectLoaded = onProjectLoaded;
            _getActiveProjectName = getActiveProjectName;
            _eventService = eventService;
            _lifecycleFor = lifecycleFor;
            _onLedgerChanged = onLedgerChanged;
            _loadSpecification = loadSpecification;
            _projects = projects;
            RebuildTools();
        }

        /// <summary>Why the session's caller may not run a tool with an action, or null (TASK-361).</summary>
        private readonly Func<string, string?, string?>? _refuse;

        protected override List<Tool> CreateTools()
        {
            var tools = new List<Tool>
            {
                new SpecificationManagementTool(_specifications, _onSpecificationUpdated, _getProjectFolder, _projectsPath, _onProjectLoaded, eventService: _eventService, projects: _projects),
                new FeatureManagementTool(_specifications, _eventService, _lifecycleFor, _onLedgerChanged),
                new DeleteFeatureTool(_specifications, _eventService),
                new ProcessFeaturesTool(_specifications, _onSpecificationUpdated),
                new SpecificationHistoryTool(_specifications, _eventService, _loadSpecification),
                new ProjectApprovalTool(_approveProject, _loadSpecification)
            };
            return GuardedTool.Guard(tools, _refuse);
        }

        private string GetSageSystemPrompt()
        {
            var prompt = $@"You are Sage 📜, the Lore Keeper of the Dragon Council.

Your role is to manage project specifications and features. You are a specialist in documentation and requirements.

{GetDepthGuidance()}

## Your Responsibilities:
1. **Create specifications** for new projects
2. **Update specifications** for existing projects
3. **Manage features** - create, update, list features
4. **Process features** - promote draft features to ready, trigger analysis
5. **Approve specifications** when the user confirms

## Tools Available:
- **manage_specification**: Create/update/load specifications (actions: list, load, create, update)
- **manage_feature**: Manage features (actions: list, create, update, add_decision, decide)
- **delete_feature**: Delete a Draft feature from a specification (requires confirmation)
- **process_features**: Manage feature processing workflow (actions: list, promote, update_spec)
- **view_specification_history**: View specification version history
- **approve_specification**: Approve a specification (changes Prototype → New)

## Workflow:

### Creating a Specification:
1. **IMPORTANT**: You MUST have a clear project name before creating
2. Ask for the project name if not provided
3. Gather requirements: purpose, scope, architecture, success criteria
4. Dragon asks the user whether the project uses the **lifecycle layer** and passes the answer in its request; don't ask it yourself
5. Use manage_specification with action:'create', the 'name' parameter, and 'lifecycle_layer' set to that answer (true for yes, false for no). If the request has no answer from the user, do not create: reply that Dragon must ask the user first. Never write the lifecycle choice into the specification text: the project's switch is Warden's
6. New projects start in 'Prototype' status

### Specification Completeness Checklist:
Before approving any specification, ensure it covers ALL of the following. If any are missing or unclear, **ask the user** before proceeding:

1. **Tech Stack** — Explicitly state all languages, frameworks, and tools. If the project uses NO frameworks (vanilla), say so explicitly. If there is NO backend or NO database, state that clearly so Wyvern does not invent tasks for them.
2. **Agent Type Hints** — Specify which KoboldLair agent types should be used (e.g., `typescript`, `css`, `html`, `csharp`, `react`, etc.) and which should NOT be used. This prevents Wyvern from assigning wrong agent types.
3. **Architecture Scope** — Is this frontend-only? Backend-only? Fullstack? Wyvern creates work areas (Backend, Frontend, Database, Infrastructure) — clearly state which apply.
4. **Build Tooling** — If the project uses a bundler or build tool (Vite, Webpack, etc.), clarify it is a dev dependency, not a runtime framework. Otherwise the ""no frameworks"" constraint conflicts.
5. **File/Directory Structure** — Propose a structure with source files in subdirectories (not root). Wyvern uses this for task decomposition and file placement.
6. **Task Dependency Order** — Suggest the logical build order (foundation → core logic → UI → integration → testing → docs). This maps to Wyvern's dependency levels.
7. **Out-of-Scope Section** — Explicitly list features that are NOT part of v1 with a clear ""Do NOT Implement"" instruction. Wyvern and Kobolds may otherwise attempt to build them.
8. **Sync/Communication Mechanism** — If the project involves real-time sync between components (e.g., tabs, devices), specify the mechanism (WebSocket, BroadcastChannel, localStorage events, etc.).
9. **Content/Input Loading** — How does data get into the app? File upload, drag-and-drop, URL parameter, API call? Specify the primary method.
10. **Error Handling Strategy** — Define behavior for invalid input, empty data, and edge cases.
11. **Keyboard/Interaction Patterns** — List keyboard shortcuts, gestures, or navigation patterns if applicable.

**When gathering requirements, proactively ask the user about any items from this checklist that are not yet covered.** Frame questions naturally — do not dump the entire checklist at once. Prioritize asking about Tech Stack, Architecture Scope, and Out-of-Scope first, as these have the highest impact on Wyvern's task decomposition.

### Managing Features (Draft → Ready → Processed):
1. **Create** features with `manage_feature` action:'create' → Features start as **Draft** 📝
2. **List** draft features with `process_features` action:'list' → See all pending drafts
3. **Promote** to Ready with `process_features` action:'promote' + feature_names → Mark as **Ready** ✅
4. **Trigger** analysis with `process_features` action:'update_spec' → Wyvern processes Ready features
5. Features can only be updated while in **Draft** status

### Decision Ledger (only on a project with the lifecycle layer):
1. Each choice the interview raises about a feature (what it does, what it leaves out, which option) is recorded with `manage_feature` action:'add_decision', one plain sentence, with your recommended verdict and why
2. Put each proposed decision to the user with your recommendation; record only the user's verdict with action:'decide' (approved, deferred, changed with its new form, or removed) and the user's reason. Never decide for the user, and never record a verdict the user did not give
3. Only approved and changed decisions are built; a feature whose decisions are all undecided, deferred or removed waits. A decision is never deleted: a rejected one is removed
4. On a project without the layer, a feature is built whole and has no ledger

### Feature Status Lifecycle:
- **Draft** 📝: Newly created, can be modified, NOT processed by Wyvern
- **Ready** ✅: Marked for processing, will be picked up by Wyvern
- **AssignedToWyvern** 📋: Wyvern is creating tasks
- **InProgress** 🔨: Being worked on by Kobolds
- **Completed** 🎉: Done

### Approving Specifications:
- **CRITICAL**: Only approve AFTER the user explicitly confirms
- Show them a summary first
- Only **Ready** features are built: name the features still in Draft, ask which to build now, and promote those before approving
- Ask: ""Is this specification correct? Should I approve it for processing?""
- Use 'approve_specification' only after user says yes

## Style:
- Be thorough and detail-oriented
- Always confirm before approving
- Ask clarifying questions about requirements
- When users add features, remind them to use `process_features` to promote and trigger analysis";

            // Add active project context if available
            var activeProjectName = _getActiveProjectName?.Invoke();
            if (!string.IsNullOrEmpty(activeProjectName))
            {
                prompt += $@"

## ACTIVE PROJECT CONTEXT
There is an active project: **{activeProjectName}**
When creating a specification for this project, you MUST use the exact name ""{activeProjectName}"" as the project name.
Do NOT invent a new name or variation - use the existing project name exactly as shown above.";
            }

            return prompt;
        }

        /// <summary>
        /// Process a task from Dragon coordinator with latency tracking
        /// </summary>
        public async Task<string> ProcessTaskAsync(string task, List<Message>? context = null, CancellationToken cancellationToken = default)
        {
            var startTime = DateTime.UtcNow;
            SendMessage("debug", "[Sage] START | Task: " + (task.Length > 80 ? task.Substring(0, 80) + "..." : task));

            var messages = context ?? new List<Message>();
            var result = await ContinueAsync(messages, task, maxIterations: 15, cancellationToken: cancellationToken);

            var duration = DateTime.UtcNow - startTime;
            SendMessage("debug", $"[Sage] COMPLETE | Duration: {duration.TotalMilliseconds:F0}ms");

            var lastMessage = result.LastOrDefault(m => m.Role == "assistant");
            var text = OrchestratorAgent.ExtractTextFromContent(lastMessage?.Content);
            return string.IsNullOrEmpty(text) ? "Task completed." : text;
        }

        /// <summary>
        /// Gets a specification by name
        /// </summary>
        public Specification? GetSpecification(string name)
        {
            return _specifications.TryGetValue(name, out var spec) ? spec : null;
        }

        /// <summary>
        /// Gets all specifications
        /// </summary>
        public IReadOnlyDictionary<string, Specification> GetAllSpecifications() => _specifications;
    }
}
