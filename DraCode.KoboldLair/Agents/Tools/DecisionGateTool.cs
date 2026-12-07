using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Shows and changes a project's decision gate (TASK-023, FEATURE-029) for Warden: when a person, rather than the
    /// automatic route, decides an escalation, and how much Kobolds may ask. Only the caller's own projects.
    /// </summary>
    public class DecisionGateTool : Tool
    {
        private readonly Func<string, Project?> _findProject;
        private readonly Func<IReadOnlyList<(string Id, string Name)>> _visibleProjects;
        private readonly Func<DecisionGatePolicy> _serverDefault;
        private readonly Func<string, DecisionGatePolicy, Task<bool>> _set;

        /// <param name="findProject">A project by name or id.</param>
        /// <param name="visibleProjects">The caller's projects; any other reads as not found.</param>
        /// <param name="serverDefault">The server-wide default (<c>KoboldLair:DecisionGate</c>).</param>
        /// <param name="set">Stores a project's overrides; false when the project is gone.</param>
        public DecisionGateTool(Func<string, Project?> findProject, Func<IReadOnlyList<(string Id, string Name)>> visibleProjects,
            Func<DecisionGatePolicy> serverDefault, Func<string, DecisionGatePolicy, Task<bool>> set)
        {
            _findProject = findProject;
            _visibleProjects = visibleProjects;
            _serverDefault = serverDefault;
            _set = set;
        }

        public override string Name => "decision_gate";

        public override string Description =>
            "Shows or changes when a person decides instead of the agents, per project. Knobs: priority (escalations on tasks " +
            "at this priority or above go to the person: off, low, normal, high, critical), confidence (an escalation whose " +
            "latest reflection is below this percentage goes to the person; 0 is off), ask (whether Kobolds may ask the person: " +
            "true/false), max_questions (per task; 0 is no cap), timeout_minutes (how long a parked escalation or question " +
            "waits before the automatic route or 'no answer'; 0 waits until answered), plan_revision_approval and " +
            "task_refinement_approval (true/false: a plan revision or task refinement answering an escalation waits for the person " +
            "to Apply, Reject or ask for another proposal; a timeout applies it). An unset knob follows the server " +
            "default. 'clear' makes a knob follow the default again. A change applies to the next escalation; waiting tasks " +
            "stay as they are.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "status", "set", "clear" }, description = "status, set or clear" },
                project = new { type = "string", description = "Name or ID of the project" },
                knob = new { type = "string", @enum = new[] { "priority", "confidence", "ask", "max_questions", "timeout_minutes", "plan_revision_approval", "task_refinement_approval" },
                    description = "The knob to set or clear" },
                value = new { type = "string", description = "The value for set" }
            },
            required = new[] { "action", "project" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: the project store's setter takes none
            var action = Arg(input, "action")?.ToLowerInvariant();
            var name = Arg(input, "project");
            if (string.IsNullOrEmpty(name))
                return "Error: project is required";
            var project = _findProject(name);
            if (project == null || !_visibleProjects().Any(v => v.Id == project.Id))
                return $"Project '{name}' not found.";

            if (action == "status")
                return Status(project);
            if (action is not ("set" or "clear"))
                return "Error: action must be status, set or clear";

            var knob = Arg(input, "knob")?.ToLowerInvariant();
            var policy = Copy(project.DecisionGate);
            var error = action == "clear" ? Clear(policy, knob) : Set(policy, knob, Arg(input, "value"));
            if (error != null)
                return $"Error: {error}";
            if (!await _set(project.Id, policy))
                return $"Project '{name}' not found.";
            project.DecisionGate = policy;
            return $"Changed. {Status(project)} It applies to the next escalation or question; tasks already waiting stay as they are.";
        }

        private string Status(Project project)
        {
            var overrides = project.DecisionGate ?? new DecisionGatePolicy();
            var server = _serverDefault();
            var effective = DecisionGatePolicy.Effective(project.DecisionGate, server);
            string Line(string label, object? own, object? value) =>
                $"- {label}: {value?.ToString() ?? "not set"}{(own == null ? " (server default)" : "")}";
            return $"Decision gate of '{project.Name}':\n"
                   + Line("priority", overrides.PersonDecidesFromPriority, effective.PersonDecidesFromPriority ?? GatePriority.Off) + "\n"
                   + Line("confidence", overrides.PersonDecidesBelowConfidence, effective.PersonDecidesBelowConfidence ?? 0) + "\n"
                   + Line("ask", overrides.AllowAskHuman, effective.AllowAskHuman ?? true) + "\n"
                   + Line("max_questions", overrides.MaxQuestionsPerTask, effective.MaxQuestionsPerTask ?? 0) + "\n"
                   + Line("timeout_minutes", overrides.DecisionTimeoutMinutes, effective.DecisionTimeoutMinutes ?? 0) + "\n"
                   + Line("plan_revision_approval", overrides.PlanRevisionApproval, effective.PlanRevisionApproval ?? false) + "\n"
                   + Line("task_refinement_approval", overrides.TaskRefinementApproval, effective.TaskRefinementApproval ?? false);
        }

        private static string? Clear(DecisionGatePolicy policy, string? knob)
        {
            switch (knob)
            {
                case "priority": policy.PersonDecidesFromPriority = null; return null;
                case "confidence": policy.PersonDecidesBelowConfidence = null; return null;
                case "ask": policy.AllowAskHuman = null; return null;
                case "max_questions": policy.MaxQuestionsPerTask = null; return null;
                case "timeout_minutes": policy.DecisionTimeoutMinutes = null; return null;
                case "plan_revision_approval": policy.PlanRevisionApproval = null; return null;
                case "task_refinement_approval": policy.TaskRefinementApproval = null; return null;
                default: return KnobList;
            }
        }

        private static string? Set(DecisionGatePolicy policy, string? knob, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "value is required for set";
            switch (knob)
            {
                case "priority":
                    if (!Enum.TryParse<GatePriority>(value, ignoreCase: true, out var p) || !Enum.IsDefined(p))
                        return "priority is off, low, normal, high or critical";
                    policy.PersonDecidesFromPriority = p;
                    return null;
                case "confidence":
                    if (!int.TryParse(value.TrimEnd('%'), out var c) || c is < 0 or > 100)
                        return "confidence is a percentage from 0 (off) to 100";
                    policy.PersonDecidesBelowConfidence = c;
                    return null;
                case "ask":
                    if (!bool.TryParse(value, out var ask))
                        return "ask is true or false";
                    policy.AllowAskHuman = ask;
                    return null;
                case "max_questions":
                    if (!int.TryParse(value, out var cap) || cap < 0)
                        return "max_questions is a whole number, 0 for no cap";
                    policy.MaxQuestionsPerTask = cap;
                    return null;
                case "timeout_minutes":
                    if (!int.TryParse(value, out var minutes) || minutes < 0)
                        return "timeout_minutes is a whole number, 0 to wait until answered";
                    policy.DecisionTimeoutMinutes = minutes;
                    return null;
                case "plan_revision_approval":
                case "task_refinement_approval":
                    if (!bool.TryParse(value, out var approve))
                        return $"{knob} is true or false";
                    if (knob == "plan_revision_approval")
                        policy.PlanRevisionApproval = approve;
                    else
                        policy.TaskRefinementApproval = approve;
                    return null;
                default:
                    return KnobList;
            }
        }

        private static DecisionGatePolicy Copy(DecisionGatePolicy? p) => new()
        {
            PersonDecidesFromPriority = p?.PersonDecidesFromPriority,
            PersonDecidesBelowConfidence = p?.PersonDecidesBelowConfidence,
            AllowAskHuman = p?.AllowAskHuman,
            MaxQuestionsPerTask = p?.MaxQuestionsPerTask,
            DecisionTimeoutMinutes = p?.DecisionTimeoutMinutes,
            PlanRevisionApproval = p?.PlanRevisionApproval,
            TaskRefinementApproval = p?.TaskRefinementApproval,
        };

        private const string KnobList =
            "knob must be priority, confidence, ask, max_questions, timeout_minutes, plan_revision_approval or task_refinement_approval";

        private static string? Arg(Dictionary<string, object> input, string key) =>
            input.TryGetValue(key, out var v) ? v?.ToString()?.Trim() : null;
    }
}
