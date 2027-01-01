using System.Text;
using Birko.AI.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for batch task operations: unblocking blocked tasks and reassigning tasks to different agent types.
    /// </summary>
    public class BatchTaskTool : Tool
    {
        private readonly DrakeFactory _drakeFactory;
        private readonly CallerProjects _projects;

        public BatchTaskTool(DrakeFactory drakeFactory, CallerProjects projects)
        {
            _drakeFactory = drakeFactory;
            _projects = projects;
        }

        public override string Name => "batch_task_operations";

        public override string Description => @"Batch operations on tasks. Actions:
- 'reset_blocked' - Reset all BlockedByFailure tasks in a project to Unassigned so they can be re-evaluated
- 'list_blocked' - List all blocked tasks across projects
- 'reassign' - Change the agent type for a task (e.g., switch from 'coding' to 'csharp') and reset it for execution

Examples:
- List blocked: {""action"": ""list_blocked""}
- Reset blocked: {""action"": ""reset_blocked"", ""project"": ""my-project""}
- Reassign: {""action"": ""reassign"", ""task_id"": ""abc123"", ""agent_type"": ""csharp""}";

        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action: 'list_blocked', 'reset_blocked', 'reassign'",
                    @enum = new[] { "list_blocked", "reset_blocked", "reassign" }
                },
                project = new
                {
                    type = "string",
                    description = "Project ID or name (for 'reset_blocked')"
                },
                task_id = new
                {
                    type = "string",
                    description = "The task (for 'reassign'): its id, the first 8 characters of it, or its tag (e.g. api-1)"
                },
                agent_type = new
                {
                    type = "string",
                    description = "New agent type (for 'reassign'): csharp, javascript, python, react, typescript, html, css, php, cpp, coding, documentation, test, debug, refactor, etc."
                }
            },
            required = new[] { "action" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            try
            {
                var action = input.TryGetValue("action", out var a) ? a?.ToString()?.ToLowerInvariant() : null;

                return action switch
                {
                    "list_blocked" => ListBlocked(cancellationToken),
                    "reset_blocked" => await ResetBlockedAsync(input, cancellationToken),
                    "reassign" => await ReassignTaskAsync(input, cancellationToken),
                    _ => $"Error: Unknown action '{action}'. Use: list_blocked, reset_blocked, reassign"
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error: {ex.Message}";
            }
        }

        private string ListBlocked(CancellationToken cancellationToken)
        {
            var allProjects = _projects.All;
            var blockedTasks = new List<(string ProjectName, string ProjectId, string TaskId, string Description, string? ErrorMessage)>();
            var unreadable = new List<string>();

            foreach (var project in allProjects)
            {
                var areas = ProjectTasks.Areas(_drakeFactory, project, cancellationToken);
                if (ProjectTasks.UnreadableNote(areas) is { Length: > 0 } note)
                    unreadable.Add($"{project.Name}: {note}");
                blockedTasks.AddRange(areas.SelectMany(a => a.Tasks).Where(t => t.Status == TaskStatus.BlockedByFailure)
                    .Select(t => (project.Name, project.Id, t.Id, t.Task, t.ErrorMessage)));
            }

            if (blockedTasks.Count == 0)
                return string.Join("\n", unreadable.Prepend("No blocked tasks found across any project."));

            var sb = new StringBuilder();
            sb.AppendLine($"Found {blockedTasks.Count} blocked task(s):\n");

            foreach (var group in blockedTasks.GroupBy(t => (t.ProjectName, t.ProjectId)))
            {
                sb.AppendLine($"**{group.Key.ProjectName}** ({group.Key.ProjectId})");
                foreach (var t in group)
                {
                    sb.AppendLine($"  - `{t.TaskId[..Math.Min(8, t.TaskId.Length)]}`: {t.Description}");
                    if (!string.IsNullOrEmpty(t.ErrorMessage))
                        sb.AppendLine($"    Blocked reason: {t.ErrorMessage}");
                }
                sb.AppendLine();
            }

            foreach (var note in unreadable)
                sb.AppendLine(note);
            sb.AppendLine("Use `{\"action\": \"reset_blocked\", \"project\": \"<name-or-id>\"}` to unblock all tasks in a project.");
            return sb.ToString();
        }

        private async Task<string> ResetBlockedAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("project", out var projObj) || string.IsNullOrEmpty(projObj?.ToString()))
                return "Error: 'project' is required for 'reset_blocked'.";

            var projectIdOrName = projObj.ToString()!;
            var project = _projects.Find(projectIdOrName);
            if (project == null)
                return $"Project '{projectIdOrName}' not found.";

            // Every area, and the task store with it (TASK-398): a fully blocked area has no Drake, so it was left out
            var areas = ProjectTasks.Areas(_drakeFactory, project, cancellationToken);
            var unreadable = ProjectTasks.UnreadableNote(areas);
            if (unreadable.Length > 0)
                unreadable = "\n" + unreadable;
            var resetCount = 0;
            foreach (var task in areas.SelectMany(a => a.Tasks).Where(t => t.Status == TaskStatus.BlockedByFailure).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await _drakeFactory.ResetBlockedTaskAsync(project, task.Id))
                    resetCount++;
            }

            if (resetCount == 0)
                return $"No blocked tasks found in project {project.Name}." + unreadable;

            var suffix = areas.All(a => a.Drake == null)
                ? "Tasks will be re-evaluated when Drake starts."
                : "Drake will re-evaluate dependencies on the next cycle.";
            return $"Reset {resetCount} blocked task(s) to Unassigned in project {project.Name}.\n{suffix}" + unreadable;
        }

        private async Task<string> ReassignTaskAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("task_id", out var taskIdObj) || string.IsNullOrEmpty(taskIdObj?.ToString()))
                return "Error: 'task_id' is required for 'reassign'.";
            if (!input.TryGetValue("agent_type", out var agentObj) || string.IsNullOrEmpty(agentObj?.ToString()))
                return "Error: 'agent_type' is required for 'reassign'.";

            var taskId = taskIdObj.ToString()!;
            var newAgentType = agentObj.ToString()!;

            // Validate agent type
            var normalized = AgentTypeValidator.Normalize(newAgentType);
            if (normalized == "coding" && !newAgentType.Equals("coding", StringComparison.OrdinalIgnoreCase))
            {
                // Normalize mapped it to a fallback — warn but proceed
            }

            var found = ProjectTasks.Find(_drakeFactory, _projects.All, taskId, cancellationToken);
            if (found.Error != null)
                return found.Error;
            if (found.Task != null)
                taskId = found.Task.Id;

            if (found.Project is { } project)
            {
                // Try in-memory Drakes first
                var drakes = _drakeFactory.GetDrakesForProject(project.Id);
                foreach (var (drake, _) in drakes)
                {
                    var task = drake.GetAllTasks().FirstOrDefault(t => t.Id == taskId);
                    if (task == null) continue;

                    if (task.Status == TaskStatus.Done)
                        return $"Task {taskId[..Math.Min(8, taskId.Length)]} is already Done and cannot be reassigned.";
                    if (TaskLifecycle.IsParked(task.Status))
                        return $"Task {taskId[..Math.Min(8, taskId.Length)]} is waiting on a pending decision and cannot be reassigned until it is answered.";

                    var oldAgent = task.AssignedAgent;
                    await drake.ReassignTaskAsync(task, normalized); // its run is stopped first (TASK-378)

                    return $"Reassigned task `{taskId[..Math.Min(8, taskId.Length)]}` from {oldAgent} to {normalized}.\n" +
                           $"Project: {project.Name}\n" +
                           $"Task: {task.Task}\n" +
                           $"Task will be picked up by Drake on the next cycle.";
                }

                // An area no Drake holds
                foreach (var (area, filePath) in project.Paths.TaskFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tracker = new TaskTracker();
                    tracker.LoadFromFile(filePath);
                    var task = tracker.GetTaskById(taskId);
                    if (task == null) continue;

                    if (task.Status == TaskStatus.Done)
                        return $"Task {taskId[..Math.Min(8, taskId.Length)]} is already Done and cannot be reassigned.";
                    if (TaskLifecycle.IsParked(task.Status))
                        return $"Task {taskId[..Math.Min(8, taskId.Length)]} is waiting on a pending decision and cannot be reassigned until it is answered.";

                    var oldAgent = task.AssignedAgent;
                    task.AssignedAgent = normalized;
                    tracker.UpdateTask(task, TaskStatus.Unassigned);
                    tracker.ClearError(task);
                    tracker.SaveToFile(filePath);

                    return $"Reassigned task `{taskId[..Math.Min(8, taskId.Length)]}` from {oldAgent} to {normalized}.\n" +
                           $"Project: {project.Name}\n" +
                           $"Task: {task.Task}\n" +
                           $"(Reset via file — task will be picked up when Drake starts)";
                }
            }

            return $"Task {taskId[..Math.Min(8, taskId.Length)]} not found in any project.";
        }
    }
}
