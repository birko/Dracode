using Birko.AI.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Cancels a task for Warden (TASK-210, FEATURE-078 D1): it won't be done, is never picked up again, and the tasks
    /// waiting on it are flagged blocked. Done tasks, cancelled ones, and ones waiting on a person's decision are refused.
    /// Only the caller's own projects.
    /// </summary>
    public class CancelTaskTool : Tool
    {
        private readonly DrakeFactory _drakes;
        private readonly ProjectService _projects;
        private readonly Func<IReadOnlyList<(string Id, string Name)>> _visibleProjects;

        public CancelTaskTool(DrakeFactory drakes, ProjectService projects, Func<IReadOnlyList<(string Id, string Name)>> visibleProjects)
        {
            _drakes = drakes;
            _projects = projects;
            _visibleProjects = visibleProjects;
        }

        public override string Name => "cancel_task";

        public override string Description =>
            "Cancels a task the user no longer wants done: it is never picked up again, and tasks that depend on it show as " +
            "blocked. A done task, an already cancelled one, or one waiting on the user's decision cannot be cancelled.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                project = new { type = "string", description = "Name or ID of the project" },
                task = new { type = "string", description = "The task: its id, the first 8 characters of it, or its tag (e.g. api-1)" },
                reason = new { type = "string", description = "Why it is cancelled, in the user's words" }
            },
            required = new[] { "project", "task" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            var name = input.TryGetValue("project", out var p) ? p?.ToString()?.Trim() : null;
            var reference = input.TryGetValue("task", out var t) ? t?.ToString()?.Trim() : null;
            var reason = input.TryGetValue("reason", out var r) ? r?.ToString() : null;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(reference))
                return "Error: project and task are required";

            var project = _projects.FindProjectByName(name) ?? _projects.GetProject(name);
            if (project == null || !_visibleProjects().Any(v => v.Id == project.Id))
                return $"Project '{name}' not found.";

            var matches = TasksOf(project, cancellationToken).Where(task => Matches(task, reference)).ToList();
            if (matches.Count == 0)
                return $"No task '{reference}' in '{project.Name}'.";
            if (matches.Count > 1)
                return $"'{reference}' matches {matches.Count} tasks in '{project.Name}'; give its full id.";

            var task = matches[0];
            var result = await _drakes.CancelTaskAsync(project, task.Id, reason);
            return result.Outcome switch
            {
                TaskCancelOutcome.Cancelled => $"Cancelled task {Label(task)} in '{project.Name}'. It won't be picked up again; tasks that depend on it show as blocked.",
                TaskCancelOutcome.NotCancellable => $"Task {Label(task)} is {TaskLifecycle.State(result.Status!.Value)}" +
                    (TaskLifecycle.IsParked(result.Status.Value) ? " and waits on the user's decision: answer that instead." : ", so it cannot be cancelled."),
                _ => $"No task '{reference}' in '{project.Name}'."
            };
        }

        /// <summary>The project's tasks: from its Drakes where one holds an area, else from the area's task file.</summary>
        private List<TaskRecord> TasksOf(Models.Projects.Project project, CancellationToken cancellationToken)
        {
            var tasks = _drakes.GetDrakesByProject(project.Id).SelectMany(d => d.GetAllTasks()).ToList();
            foreach (var file in project.Paths.TaskFiles.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tracker = new TaskTracker();
                tracker.LoadFromFile(file);
                tasks.AddRange(tracker.GetAllTasks().Where(f => tasks.All(known => known.Id != f.Id)));
            }
            return tasks;
        }

        private static bool Matches(TaskRecord task, string reference) =>
            string.Equals(task.Id, reference, StringComparison.OrdinalIgnoreCase) ||
            (reference.Length >= 8 && task.Id.StartsWith(reference, StringComparison.OrdinalIgnoreCase)) ||
            TaskTags.Is(task.Task, reference.Trim('[', ']'));

        private static string Label(TaskRecord task) =>
            TaskTags.Of(task.Task) is { } tag ? $"{tag} ({task.Id[..Math.Min(8, task.Id.Length)]})" : task.Id[..Math.Min(8, task.Id.Length)];
    }
}
