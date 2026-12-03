using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Shows and switches a project's lifecycle layer (TASK-211, FEATURE-078 D5) for Warden: the checker agents, the
    /// person's escalation card and fix tasks for repeated failures. Only the caller's own projects.
    /// </summary>
    public class LifecycleLayerTool : Tool
    {
        private readonly Func<string, Project?> _findProject;
        private readonly Func<string, bool, Task<bool>> _setEnabled;
        private readonly Func<IReadOnlyList<(string Id, string Name)>> _visibleProjects;
        private readonly Func<string, bool, Task<bool>>? _setCommits;

        /// <param name="findProject">A project by name or id.</param>
        /// <param name="setEnabled">Switches the layer of the project with that id; false when it is gone.</param>
        /// <param name="visibleProjects">The caller's projects; any other reads as not found.</param>
        /// <param name="setCommits">Whether KoboldLair commits the project's lifecycle files (TASK-213).</param>
        public LifecycleLayerTool(Func<string, Project?> findProject, Func<string, bool, Task<bool>> setEnabled,
            Func<IReadOnlyList<(string Id, string Name)>> visibleProjects, Func<string, bool, Task<bool>>? setCommits = null)
        {
            _findProject = findProject;
            _setEnabled = setEnabled;
            _visibleProjects = visibleProjects;
            _setCommits = setCommits;
        }

        public override string Name => "lifecycle_layer";

        public override string Description =>
            "Shows or switches a project's lifecycle layer: when on, finished tasks also go through the checker agents " +
            "(intent, correctness, comments), a task that keeps failing its checks escalates to the person instead of failing, " +
            "and repeated failures and monitor alerts become tracked fix tasks; the plan, README, AGENTS.md, CHANGELOG and " +
            "features are kept at the repository root. Questions climb the agent chain either way. New projects start with it on " +
            "unless the person declined; imported and older projects start off. commits_on / commits_off set whether KoboldLair " +
            "commits the lifecycle files it writes (on for a new project, off for an imported one).";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = new[] { "status", "on", "off", "commits_on", "commits_off" },
                    description = "status, on, off, or commits_on / commits_off" },
                project = new { type = "string", description = "Name or ID of the project" }
            },
            required = new[] { "action", "project" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            // Nothing here takes a cancellation token: the lifecycle switch callbacks take no token
            var action = input.TryGetValue("action", out var a) ? a?.ToString()?.Trim().ToLowerInvariant() : null;
            var name = input.TryGetValue("project", out var p) ? p?.ToString()?.Trim() : null;
            if (string.IsNullOrEmpty(name))
                return "Error: project is required";

            var project = _findProject(name);
            if (project == null || !_visibleProjects().Any(v => v.Id == project.Id))
                return $"Project '{name}' not found.";

            switch (action)
            {
                case "status":
                    return $"The lifecycle layer is {(project.LifecycleEnabled ? "on" : "off")} for '{project.Name}', and KoboldLair " +
                           (project.LifecycleCommits ? "commits its lifecycle files." : "does not commit its lifecycle files (they are left for you to commit).");
                case "commits_on":
                case "commits_off":
                    if (_setCommits == null)
                        return "Error: the commit setting is not available here.";
                    var commits = action == "commits_on";
                    if (!await _setCommits(project.Id, commits))
                        return $"Project '{name}' not found.";
                    return commits
                        ? $"KoboldLair now commits the lifecycle files it writes in '{project.Name}'."
                        : $"KoboldLair will not commit the lifecycle files it writes in '{project.Name}'; they are left for you to review and commit.";
                case "on":
                case "off":
                    var on = action == "on";
                    if (!await _setEnabled(project.Id, on))
                        return $"Project '{name}' not found.";
                    return on
                        ? $"The lifecycle layer is now on for '{project.Name}': finished tasks also go through the checker agents from the next check."
                        : $"The lifecycle layer is now off for '{project.Name}': finished tasks get only the acceptance check, as before. Nothing recorded is removed.";
                default:
                    return "Error: action must be status, on, off, commits_on or commits_off";
            }
        }
    }
}
