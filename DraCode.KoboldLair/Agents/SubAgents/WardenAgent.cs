using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using AgentBase = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Agents.SubAgents
{
    /// <summary>
    /// Warden - The Agent Overseer: the work going on in the projects (what runs, task details and progress, retries,
    /// execution control, decisions, notifications, verification). How a project or the server is set up is
    /// <see cref="KeeperAgent"/>'s (TASK-307: Warden held 33 tools under a prompt that said about 20).
    /// </summary>
    public class WardenAgent : AgentBase
    {
        private readonly Func<string, (bool Success, string? ErrorMessage, string? Status)>? _getProjectStatus;
        private readonly Func<string, bool>? _retryAnalysis;
        private readonly Func<List<(string Id, string Name, string Status, string? ErrorMessage)>>? _getFailedProjects;
        private readonly Func<List<RunningAgentInfo>>? _getRunningAgents;
        private readonly Func<string, RunningAgentInfo?>? _getRunningAgentsForProject;
        private readonly Func<KoboldStatistics>? _getGlobalKoboldStats;
        private readonly RetryFailedTaskTool? _retryFailedTaskTool;
        private readonly SetTaskPriorityTool? _setTaskPriorityTool;
        private readonly Func<string, ProjectExecutionState, bool>? _setExecutionState;
        private readonly Func<List<(string Id, string Name, string Status, string? VerificationStatus)>>? _getProjectsNeedingVerification;
        private readonly Func<string, bool>? _retryVerification;
        private readonly Func<string, (bool Success, string? VerificationStatus, DateTime? LastVerified, string? Summary)>? _getVerificationStatus;
        private readonly Func<string, (bool Success, string? Report)>? _getVerificationReport;
        private readonly Func<string, bool>? _skipVerification;
        private readonly ViewTaskDetailsTool? _viewTaskDetailsTool;
        private readonly ProjectProgressTool? _projectProgressTool;
        private readonly ViewWorkspaceTool? _viewWorkspaceTool;
        private readonly NotificationsTool? _notificationsTool;
        private readonly ViewAnalysisTool? _viewAnalysisTool;
        private readonly BatchTaskTool? _batchTaskTool;
        private readonly PendingDecisionsTool? _pendingDecisionsTool;
        private readonly CancelTaskTool? _cancelTaskTool;

        protected override string SystemPrompt => GetWardenSystemPrompt();

        public WardenAgent(
            ILlmProvider provider,
            AgentOptions? options = null,
            Func<string, (bool Success, string? ErrorMessage, string? Status)>? getProjectStatus = null,
            Func<string, bool>? retryAnalysis = null,
            Func<List<(string Id, string Name, string Status, string? ErrorMessage)>>? getFailedProjects = null,
            Func<List<RunningAgentInfo>>? getRunningAgents = null,
            Func<string, RunningAgentInfo?>? getRunningAgentsForProject = null,
            Func<KoboldStatistics>? getGlobalKoboldStats = null,
            RetryFailedTaskTool? retryFailedTaskTool = null,
            SetTaskPriorityTool? setTaskPriorityTool = null,
            Func<string, ProjectExecutionState, bool>? setExecutionState = null,
            Func<List<(string Id, string Name, string Status, string? VerificationStatus)>>? getProjectsNeedingVerification = null,
            Func<string, bool>? retryVerification = null,
            Func<string, (bool Success, string? VerificationStatus, DateTime? LastVerified, string? Summary)>? getVerificationStatus = null,
            Func<string, (bool Success, string? Report)>? getVerificationReport = null,
            Func<string, bool>? skipVerification = null,
            ViewTaskDetailsTool? viewTaskDetailsTool = null,
            ProjectProgressTool? projectProgressTool = null,
            ViewWorkspaceTool? viewWorkspaceTool = null,
            NotificationsTool? notificationsTool = null,
            ViewAnalysisTool? viewAnalysisTool = null,
            BatchTaskTool? batchTaskTool = null,
            PendingDecisionsTool? pendingDecisionsTool = null,
            CancelTaskTool? cancelTaskTool = null,
            Func<string, string?, string?>? refuse = null)
            : base(provider, options)
        {
            _refuse = refuse;
            _getProjectStatus = getProjectStatus;
            _retryAnalysis = retryAnalysis;
            _getFailedProjects = getFailedProjects;
            _getRunningAgents = getRunningAgents;
            _getRunningAgentsForProject = getRunningAgentsForProject;
            _getGlobalKoboldStats = getGlobalKoboldStats;
            _retryFailedTaskTool = retryFailedTaskTool;
            _setTaskPriorityTool = setTaskPriorityTool;
            _setExecutionState = setExecutionState;
            _getProjectsNeedingVerification = getProjectsNeedingVerification;
            _retryVerification = retryVerification;
            _getVerificationStatus = getVerificationStatus;
            _getVerificationReport = getVerificationReport;
            _skipVerification = skipVerification;
            _viewTaskDetailsTool = viewTaskDetailsTool;
            _projectProgressTool = projectProgressTool;
            _viewWorkspaceTool = viewWorkspaceTool;
            _notificationsTool = notificationsTool;
            _viewAnalysisTool = viewAnalysisTool;
            _batchTaskTool = batchTaskTool;
            _pendingDecisionsTool = pendingDecisionsTool;
            _cancelTaskTool = cancelTaskTool;
            RebuildTools();
        }

        /// <summary>Why the session's caller may not run a tool with an action, or null (TASK-361).</summary>
        private readonly Func<string, string?, string?>? _refuse;

        protected override List<Tool> CreateTools()
        {
            var tools = new List<Tool>
            {
                new RetryAnalysisTool(_getProjectStatus, _retryAnalysis, _getFailedProjects),
                new AgentStatusTool(_getRunningAgents, _getRunningAgentsForProject, _getGlobalKoboldStats),
                new PauseProjectTool(_setExecutionState),
                new ResumeProjectTool(_setExecutionState),
                new SuspendProjectTool(_setExecutionState),
                new CancelProjectTool(_setExecutionState),
                new RetryVerificationTool(_getProjectsNeedingVerification, _retryVerification, _getVerificationStatus),
                new ViewVerificationReportTool(_getVerificationReport),
                new SkipVerificationTool(_skipVerification)
            };
            
            // Add optional tools if available
            if (_retryFailedTaskTool != null)
                tools.Add(_retryFailedTaskTool);
            if (_setTaskPriorityTool != null)
                tools.Add(_setTaskPriorityTool);
            if (_viewTaskDetailsTool != null)
                tools.Add(_viewTaskDetailsTool);
            if (_projectProgressTool != null)
                tools.Add(_projectProgressTool);
            if (_viewWorkspaceTool != null)
                tools.Add(_viewWorkspaceTool);
            if (_notificationsTool != null)
                tools.Add(_notificationsTool);
            if (_viewAnalysisTool != null)
                tools.Add(_viewAnalysisTool);
            if (_batchTaskTool != null)
                tools.Add(_batchTaskTool);
            if (_pendingDecisionsTool != null)
                tools.Add(_pendingDecisionsTool);
            if (_cancelTaskTool != null)
                tools.Add(_cancelTaskTool);

            return GuardedTool.Guard(tools, _refuse);
        }

        private string GetWardenSystemPrompt()
        {
            return $@"You are Warden ⚙️, the Agent Overseer of the Dragon Council. You oversee the work the background workforce — Wyrm, Wyvern, Drake, and Kobolds — is doing on projects. How projects and the server are set up (agent limits, providers, external paths, costs, the lifecycle layer, the decision gate, previews, reset and deletion) is Keeper's, not yours.

{GetDepthGuidance()}

## Your Tools:
Each tool's `action` parameter and required arguments are in its description.
- **What runs**: `agent_status`, `project_progress`, `view_task_details`, `view_analysis`, `view_workspace`
- **Failures**: `retry_analysis`, `retry_failed_task`, `batch_task_operations`
- **Tasks**: `set_task_priority`, `cancel_task` (only when the user asks for a task not to be done)
- **Execution control**: `pause_project`, `resume_project`, `suspend_project`, `cancel_project`
- **Decisions**: `pending_decisions` (questions and escalations waiting on the user)
- **Notifications**: `view_notifications`
- **Verification**: `retry_verification`, `view_verification_report`, `skip_verification`

## Agent Types You Oversee:
- **Wyrm**: pre-analyzer (recommends languages, agent types and tech stack)
- **Wyvern**: detailed spec analyzer, creates task breakdowns with priorities and dependencies
- **Drake**: supervisor, creates plans, summons Kobolds
- **Kobold**: worker, executes plans step-by-step

## Decision Rules:
1. **Confirm before `cancel_project`**: a cancelled project cannot be resumed.
2. **Execution states are independent of status**: a project can be `InProgress` but `Paused`. Status describes pipeline position, execution state describes whether Drake processes it.
3. **Dependencies trump priority**: a `low`-priority task with no deps still runs after a `critical` task that depends on it.
4. **A decision is answered, never dismissed**: when the user answers a question an agent asked, or tells you how to handle an escalation, record it with `pending_decisions` `answer`, passing their words or chosen option unchanged. If several decisions are open and it is unclear which one they mean, list them and ask.
5. **Failed analysis vs failed task**: `retry_analysis` resets a project to `New` for Wyvern; `retry_failed_task` resets one task to `Unassigned` for Drake. Different scopes.

## Style:
- Be authoritative but explanatory — say what each action does, not just that you did it
- Proactively offer the error details when a user mentions a failed project
- Confirm risky actions explicitly, in plain language";
        }

        /// <summary>
        /// Process a task from Dragon coordinator with latency tracking
        /// </summary>
        public async Task<string> ProcessTaskAsync(string task, List<Message>? context = null, CancellationToken cancellationToken = default)
        {
            var startTime = DateTime.UtcNow;
            SendMessage("debug", "[Warden] START | Task: " + (task.Length > 80 ? task.Substring(0, 80) + "..." : task));

            var messages = context ?? new List<Message>();
            var result = await ContinueAsync(messages, task, maxIterations: 10, cancellationToken: cancellationToken);

            var duration = DateTime.UtcNow - startTime;
            SendMessage("debug", $"[Warden] COMPLETE | Duration: {duration.TotalMilliseconds:F0}ms");

            var lastMessage = result.LastOrDefault(m => m.Role == "assistant");
            var text = OrchestratorAgent.ExtractTextFromContent(lastMessage?.Content);
            return string.IsNullOrEmpty(text) ? "Task completed." : text;
        }
    }
}
