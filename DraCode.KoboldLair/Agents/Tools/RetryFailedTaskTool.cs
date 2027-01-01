using Birko.AI.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using System.Text.Json;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for retrying failed tasks. Resets failed tasks to Unassigned status
    /// so they can be picked up by Drake for execution again.
    /// </summary>
    public class RetryFailedTaskTool : Tool
    {
        private readonly DrakeFactory _drakeFactory;
        private readonly CallerProjects _projects;

        public RetryFailedTaskTool(DrakeFactory drakeFactory, CallerProjects projects)
        {
            _drakeFactory = drakeFactory;
            _projects = projects;
        }

        public override string Name => "retry_failed_task";

        public override string Description => @"Retries a failed task by resetting its status to Unassigned.
Use this when a task has failed and you want to retry it after resolving the underlying issue.
The task will be picked up by Drake on the next execution cycle.

Actions:
- 'list' - Lists all failed tasks across all projects
- 'retry' - Retries a specific task by task ID
- 'retry_all' - Retries all failed tasks for a specific project

Examples:
- List all failed tasks: {""action"": ""list""}
- Retry a specific task: {""action"": ""retry"", ""task_id"": ""abc123""}
- Retry all failed tasks in a project: {""action"": ""retry_all"", ""project_id"": ""proj-guid""}";

        public override object InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'list', 'retry', or 'retry_all'",
                    @enum = new[] { "list", "retry", "retry_all" }
                },
                task_id = new
                {
                    type = "string",
                    description = "The task to retry (required for 'retry' action): its id, the first 8 characters of it, or its tag (e.g. api-1)"
                },
                project_id = new
                {
                    type = "string",
                    description = "Project ID (required for 'retry_all' action)"
                }
            },
            required = new[] { "action" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
        {
            try
            {
                if (!arguments.TryGetValue("action", out var actionObj))
                {
                    return "Error: Missing required 'action' parameter";
                }

                var action = actionObj.ToString()?.ToLowerInvariant();

                return action switch
                {
                    "list" => ListFailedTasks(cancellationToken),
                    "retry" => await RetryTaskAsync(arguments, cancellationToken),
                    "retry_all" => await RetryAllProjectTasksAsync(arguments, cancellationToken),
                    _ => $"Error: Unknown action '{action}'. Use 'list', 'retry', or 'retry_all'"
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

        private string ListFailedTasks(CancellationToken cancellationToken)
        {
            var allProjects = _projects.All;
            var failedTasks = new List<(string ProjectName, string ProjectId, string TaskId, string Description, string? ErrorMessage)>();
            var unreadable = new List<string>();

            foreach (var project in allProjects)
            {
                var areas = ProjectTasks.Areas(_drakeFactory, project, cancellationToken);
                if (ProjectTasks.UnreadableNote(areas) is { Length: > 0 } note)
                    unreadable.Add($"{project.Name}: {note}");
                foreach (var area in areas)
                    failedTasks.AddRange(area.Tasks.Where(t => t.Status == TaskStatus.Failed).Select(t => (
                        project.Name, project.Id, t.Id, t.Task,
                        area.Drake?.GetKoboldForTask(t.Id)?.ErrorMessage ?? t.ErrorMessage)));
            }

            if (failedTasks.Count == 0)
            {
                return string.Join("\n", unreadable.Prepend("✅ No failed tasks found across all projects."));
            }

            var result = new System.Text.StringBuilder();
            result.AppendLine($"❌ Found {failedTasks.Count} failed task(s):");
            result.AppendLine();

            var groupedByProject = failedTasks.GroupBy(t => (t.ProjectName, t.ProjectId));

            foreach (var projectGroup in groupedByProject)
            {
                result.AppendLine($"**Project: {projectGroup.Key.ProjectName}** (ID: {projectGroup.Key.ProjectId})");

                foreach (var task in projectGroup)
                {
                    result.AppendLine($"  - Task ID: `{task.TaskId[..Math.Min(8, task.TaskId.Length)]}`");
                    result.AppendLine($"    Description: {task.Description}");
                    if (!string.IsNullOrEmpty(task.ErrorMessage))
                    {
                        result.AppendLine($"    Error: {task.ErrorMessage}");
                    }
                    result.AppendLine();
                }
            }

            foreach (var note in unreadable)
                result.AppendLine(note);
            result.AppendLine("To retry a task, use: `{\"action\": \"retry\", \"task_id\": \"<task-id>\"}`");
            result.AppendLine("To retry all tasks in a project, use: `{\"action\": \"retry_all\", \"project_id\": \"<project-id>\"}`");

            return result.ToString();
        }

        /// <summary>One failed task back to Unassigned, the same way the REST retry does it (TASK-153).</summary>
        private async Task<string> RetryTaskAsync(Dictionary<string, object> arguments, CancellationToken cancellationToken)
        {
            if (!arguments.TryGetValue("task_id", out var taskIdObj))
            {
                return "Error: Missing required 'task_id' parameter for 'retry' action";
            }

            var taskId = taskIdObj.ToString();
            if (string.IsNullOrEmpty(taskId))
            {
                return "Error: Invalid task_id";
            }

            var shortId = taskId[..Math.Min(8, taskId.Length)];
            // The list shows the first 8 characters of an id, so those name a task too (TASK-398)
            var found = ProjectTasks.Find(_drakeFactory, _projects.All, taskId, cancellationToken);
            if (found.Error != null)
                return found.Error;
            taskId = found.Task?.Id ?? taskId;
            IEnumerable<Project> candidates = found.Project == null ? _projects.All : [found.Project];
            foreach (var project in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var retry = await _drakeFactory.RetryFailedTaskAsync(project, taskId);
                var (outcome, status) = retry;
                switch (outcome)
                {
                    case TaskRetryOutcome.Retried:
                        return $"✅ Task {shortId} has been reset to Unassigned status and will be retried.\n" +
                               $"Project: {project.Name}" + Reopened(retry.ReopenedFrom);
                    case TaskRetryOutcome.NotFailed:
                        return $"⚠️ Task {shortId} is not in Failed status (current: {status})";
                }
            }

            return $"❌ Task {shortId} not found in any project";
        }

        private async Task<string> RetryAllProjectTasksAsync(Dictionary<string, object> arguments, CancellationToken cancellationToken)
        {
            if (!arguments.TryGetValue("project_id", out var projectIdObj))
            {
                return "Error: Missing required 'project_id' parameter for 'retry_all' action";
            }

            var projectId = projectIdObj.ToString();
            if (string.IsNullOrEmpty(projectId))
            {
                return "Error: Invalid project_id";
            }

            var project = _projects.Find(projectId);
            if (project == null)
            {
                return $"❌ Project {projectId} not found";
            }

            // Each the way one task is retried, so the task store follows (TASK-398)
            var areas = ProjectTasks.Areas(_drakeFactory, project, cancellationToken);
            var unreadable = ProjectTasks.UnreadableNote(areas);
            if (unreadable.Length > 0)
                unreadable = "\n" + unreadable;
            var retriedCount = 0;
            ProjectStatus? reopenedFrom = null;
            foreach (var task in areas.SelectMany(a => a.Tasks).Where(t => t.Status == TaskStatus.Failed).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var retry = await _drakeFactory.RetryFailedTaskAsync(project, task.Id);
                if (retry.Outcome != TaskRetryOutcome.Retried)
                    continue;
                retriedCount++;
                reopenedFrom ??= retry.ReopenedFrom;
            }

            if (retriedCount == 0)
            {
                return $"✅ No failed tasks found in project {project.Name}" + unreadable;
            }

            var suffix = areas.All(a => a.Drake == null)
                ? "Tasks will be picked up when Drake starts."
                : "Tasks will be retried on the next Drake execution cycle.";

            return $"✅ Reset {retriedCount} failed task(s) to Unassigned status in project {project.Name}.\n{suffix}" +
                   Reopened(reopenedFrom) + unreadable;
        }

        /// <summary>Says that the retry reopened a finished project (TASK-196), or nothing.</summary>
        private static string Reopened(ProjectStatus? from) => from == null
            ? ""
            : $"\nThe project was {from} and is back In progress, so its tasks run again; it is verified again when they finish.";
    }
}
