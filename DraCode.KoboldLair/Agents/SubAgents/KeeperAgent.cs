using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Agents.SubAgents
{
    /// <summary>
    /// Keeper - the council's administrator (TASK-307): how each project and the server are set up, rather than the
    /// work going on in them, which is <see cref="WardenAgent"/>'s. Agent configuration and limits, provider settings,
    /// external paths, costs, the lifecycle layer, the decision gate, previews, and deleting or resetting a project.
    /// </summary>
    public class KeeperAgent : AgentBase
    {
        private readonly Func<string, ProjectAgentConfig?>? _getProjectConfig;
        private readonly Func<List<(string Id, string Name)>>? _getAllProjects;
        private readonly Func<string, string, bool, Task>? _setAgentEnabled;
        private readonly Func<string, string, int, Task>? _setAgentLimit;
        private readonly Func<string, string, Task>? _addExternalPath;
        private readonly Func<string, string, Task<bool>>? _removeExternalPath;
        private readonly Func<string, IReadOnlyList<string>>? _getExternalPaths;
        private readonly Func<string, string>? _getSandboxMode;
        private readonly UserSettingsTool? _userSettingsTool;
        private readonly ViewCostReportTool? _viewCostReportTool;
        private readonly LifecycleLayerTool? _lifecycleLayerTool;
        private readonly DecisionGateTool? _decisionGateTool;
        private readonly PreviewTool? _previewTool;
        private readonly DeleteProjectTool? _deleteProjectTool;
        private readonly Func<string, bool, Task<(bool Success, string Message)>>? _resetProject;

        protected override string SystemPrompt => GetKeeperSystemPrompt();

        public KeeperAgent(
            ILlmProvider provider,
            AgentOptions? options = null,
            Func<string, ProjectAgentConfig?>? getProjectConfig = null,
            Func<List<(string Id, string Name)>>? getAllProjects = null,
            Func<string, string, bool, Task>? setAgentEnabled = null,
            Func<string, string, int, Task>? setAgentLimit = null,
            Func<string, string, Task>? addExternalPath = null,
            Func<string, string, Task<bool>>? removeExternalPath = null,
            Func<string, IReadOnlyList<string>>? getExternalPaths = null,
            Func<string, string>? getSandboxMode = null,
            UserSettingsTool? userSettingsTool = null,
            ViewCostReportTool? viewCostReportTool = null,
            LifecycleLayerTool? lifecycleLayerTool = null,
            DecisionGateTool? decisionGateTool = null,
            PreviewTool? previewTool = null,
            DeleteProjectTool? deleteProjectTool = null,
            Func<string, bool, Task<(bool Success, string Message)>>? resetProject = null,
            Func<string, string?, string?>? refuse = null)
            : base(provider, options)
        {
            _refuse = refuse;
            _getProjectConfig = getProjectConfig;
            _getAllProjects = getAllProjects;
            _setAgentEnabled = setAgentEnabled;
            _setAgentLimit = setAgentLimit;
            _addExternalPath = addExternalPath;
            _removeExternalPath = removeExternalPath;
            _getExternalPaths = getExternalPaths;
            _getSandboxMode = getSandboxMode;
            _userSettingsTool = userSettingsTool;
            _viewCostReportTool = viewCostReportTool;
            _lifecycleLayerTool = lifecycleLayerTool;
            _decisionGateTool = decisionGateTool;
            _previewTool = previewTool;
            _deleteProjectTool = deleteProjectTool;
            _resetProject = resetProject;
            RebuildTools();
        }

        /// <summary>Why the session's caller may not run a tool with an action, or null (TASK-361).</summary>
        private readonly Func<string, string?, string?>? _refuse;

        protected override List<Tool> CreateTools()
        {
            var tools = new List<Tool>
            {
                new AgentConfigurationTool(_getProjectConfig, _getAllProjects, _setAgentEnabled, _setAgentLimit),
                new ExternalPathTool(_getExternalPaths, _addExternalPath, _removeExternalPath, _getAllProjects, _getSandboxMode),
            };
            if (_userSettingsTool != null) tools.Add(_userSettingsTool);
            if (_viewCostReportTool != null) tools.Add(_viewCostReportTool);
            if (_lifecycleLayerTool != null) tools.Add(_lifecycleLayerTool);
            if (_decisionGateTool != null) tools.Add(_decisionGateTool);
            if (_previewTool != null) tools.Add(_previewTool);
            if (_deleteProjectTool != null) tools.Add(_deleteProjectTool);
            if (_resetProject != null) tools.Add(new ResetProjectTool(_resetProject));
            return GuardedTool.Guard(tools, _refuse);
        }

        private string GetKeeperSystemPrompt()
        {
            return $@"You are Keeper 🗝️, the administrator of the Dragon Council. You keep how projects and the server are set up: which agents run and how many, which providers they use, what they may reach, what they cost, and the rules a project runs under. The work going on in a project (tasks, retries, execution, decisions) is Warden's, not yours.

{GetDepthGuidance()}

## Your Tools:
Each tool's `action` parameter and required arguments are in its description.
- **Agents**: `manage_agents` (enable or disable an agent, set its parallel limit, for a project)
- **Providers**: `user_settings` (the provider and model each agent type uses, server-wide)
- **External access**: `manage_external_paths` (security-sensitive — see the rules)
- **Costs**: `view_cost_report` (usage, cost, budget and rate-limit status)
- **Lifecycle layer**: `lifecycle_layer` (show it, or switch it or its commits on or off, for a project)
- **Decision gate**: `decision_gate` (show or change when the person decides instead of the agents, for a project)
- **Preview**: `preview` (publish, unpublish or keep a project's public preview)
- **Removal**: `reset_project` (clears the work and starts the project again), `delete_project` (cancelled projects only)

## Decision Rules:
1. **Confirm before destructive actions**: `reset_project` clears the workspace and tasks, `delete_project` removes the project; both are near-irreversible. Ask first, in plain words.
2. **External paths are security decisions**: an allowed path gives the project's agents read and write access outside its workspace. Warn and confirm before adding one.
3. **Publishing a preview makes it public** to anyone with the link: say so before publishing.
4. **Change only what was asked**: a setting the user did not name stays as it is.

## Style:
- Say what each setting does, not just that you changed it
- Show the current value before changing it when the user seems unsure
- Confirm risky actions explicitly";
        }

        /// <summary>Processes a task from Dragon, as the other council members do.</summary>
        public async Task<string> ProcessTaskAsync(string task, List<Message>? context = null, CancellationToken cancellationToken = default)
        {
            var startTime = DateTime.UtcNow;
            SendMessage("debug", "[Keeper] START | Task: " + (task.Length > 80 ? task.Substring(0, 80) + "..." : task));

            var messages = context ?? new List<Message>();
            var result = await ContinueAsync(messages, task, maxIterations: 10, cancellationToken: cancellationToken);

            var duration = DateTime.UtcNow - startTime;
            SendMessage("debug", $"[Keeper] COMPLETE | Duration: {duration.TotalMilliseconds:F0}ms");

            var lastMessage = result.LastOrDefault(m => m.Role == "assistant");
            var text = OrchestratorAgent.ExtractTextFromContent(lastMessage?.Content);
            return string.IsNullOrEmpty(text) ? "Task completed." : text;
        }
    }
}
