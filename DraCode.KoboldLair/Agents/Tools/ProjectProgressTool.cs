using System.Text;
using Birko.AI.Tools;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for viewing project progress analytics: completion %, task breakdown, success rates, and area progress.
    /// </summary>
    public class ProjectProgressTool : Tool
    {
        private readonly DrakeFactory? _drakeFactory;
        private readonly CallerProjects _projects;
        private readonly string _projectsPath;

        public ProjectProgressTool(DrakeFactory? drakeFactory, CallerProjects projects, string projectsPath)
        {
            _drakeFactory = drakeFactory;
            _projects = projects;
            _projectsPath = projectsPath;
        }

        public override string Name => "project_progress";

        public override string Description =>
            "View project progress analytics: overall completion percentage, task breakdown by status, area progress, " +
            "success/failure rates, and execution timeline. Use 'overview' for a single project or 'all' for cross-project summary.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action: 'overview' (single project progress), 'all' (cross-project summary)",
                    @enum = new[] { "overview", "all" }
                },
                project = new
                {
                    type = "string",
                    description = "Project ID or name (required for 'overview')"
                }
            },
            required = new[] { "action" }
        };

        public override Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            var action = input.TryGetValue("action", out var actionVal)
                ? actionVal?.ToString()?.ToLowerInvariant()
                : "overview";

            return Task.FromResult(action switch
            {
                "overview" => ExecuteOverview(input, cancellationToken),
                "all" => ExecuteAll(cancellationToken),
                _ => $"Unknown action: {action}. Use 'overview' or 'all'."
            });
        }

        private string ExecuteOverview(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("project", out var projectVal) || string.IsNullOrEmpty(projectVal?.ToString()))
            {
                return "Error: 'project' parameter is required for 'overview'.";
            }

            try
            {
                var projectIdOrName = projectVal.ToString()!;
                var project = FindProject(projectIdOrName);
                if (project == null)
                    return $"Project '{projectIdOrName}' not found.";

                var areas = AreasOf(project, cancellationToken);
                var tasks = areas.SelectMany(a => a.Tasks).ToList();
                var unreadable = ProjectTasks.UnreadableNote(areas);
                if (tasks.Count == 0 && unreadable.Length > 0)
                    return $"No tasks could be shown for project '{project.Name}'.\n{unreadable}";
                if (tasks.Count == 0)
                {
                    if (project.Status == ProjectStatus.Prototype)
                    {
                        return $"⚠️ Project '{project.Name}' is in **Prototype** status and has not been approved for processing yet.\n\n" +
                               $"📋 **Next Step:** Use the `approve_specification` tool to approve this project.\n" +
                               $"   - This will transition the project from 'Prototype' → 'New' status\n" +
                               $"   - Wyrm will pre-analyze it and create recommendations (within 60 seconds)\n" +
                               $"   - Wyvern will break down the specification into tasks (within another 60 seconds)\n" +
                               $"   - Drake will supervise Kobold execution";
                    }
                    return $"No tasks found for project '{project.Name}'. Project may not be analyzed yet.";
                }

                var sb = new StringBuilder();
                sb.AppendLine($"# Project Progress: {project.Name}");
                sb.AppendLine();

                // Overall stats
                var total = tasks.Count;
                // The lifecycle vocabulary (TASK-210, FEATURE-078 D1), blocked as a flag
                int Count(string state) => tasks.Count(t => TaskLifecycle.State(t.Status) == state);
                var done = Count(TaskLifecycle.DoneState);
                var blocked = tasks.Count(t => TaskLifecycle.BlockedReason(t, tasks) != null);
                var percent = total > 0 ? (done * 100.0 / total) : 0;

                sb.AppendLine($"**Status:** {project.Status} | **Execution:** {project.ExecutionState}");
                sb.AppendLine();

                // Hint for Prototype status
                if (project.Status == ProjectStatus.Prototype)
                {
                    sb.AppendLine("⚠️ **This project is in Prototype status** - it has not been approved for processing yet.");
                    sb.AppendLine();
                    sb.AppendLine("📋 **Next Step:** Use the `approve_specification` tool to approve this project.");
                    sb.AppendLine("   - This will transition the project from 'Prototype' → 'New' status");
                    sb.AppendLine("   - Wyrm will then pre-analyze it (within 60 seconds)");
                    sb.AppendLine("   - Wyvern will create tasks (within another 60 seconds)");
                    sb.AppendLine("   - Drake will supervise Kobold execution");
                    sb.AppendLine();
                }

                // Progress bar
                var barLength = 20;
                var filledLength = (int)(percent / 100 * barLength);
                var bar = new string('█', filledLength) + new string('░', barLength - filledLength);
                sb.AppendLine($"**Progress:** [{bar}] {percent:F1}% ({done}/{total} tasks)");
                if (unreadable.Length > 0)
                    sb.AppendLine(unreadable);
                sb.AppendLine();

                sb.AppendLine("## Task Breakdown");
                sb.AppendLine($"- ⏳ To do: {Count(TaskLifecycle.ToDo)}");
                sb.AppendLine($"- 🔨 In progress: {Count(TaskLifecycle.InProgress)}");
                sb.AppendLine($"- 🔍 Verify: {Count(TaskLifecycle.VerifyState)}");
                sb.AppendLine($"- ✅ Done: {done}");
                sb.AppendLine($"- ❌ Failed: {Count(TaskLifecycle.FailedState)}");
                sb.AppendLine($"- ⚫ Cancelled: {Count(TaskLifecycle.CancelledState)}");
                sb.AppendLine($"- 🚫 Blocked (flag): {blocked}");

                // Warn about uncommitted tasks
                var uncommitted = tasks.Where(t => t.CommitFailed).ToList();
                if (uncommitted.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"⚠️ **{uncommitted.Count} task(s) completed but git commit failed:**");
                    foreach (var t in uncommitted)
                    {
                        var preview = t.Task.Length > 60 ? t.Task[..60] + "..." : t.Task;
                        sb.AppendLine($"  - `{t.Id[..Math.Min(8, t.Id.Length)]}` — {preview}");
                    }
                    sb.AppendLine("  Use `view_task_details` then `git_commit` to manually commit.");
                }

                // Success rate
                var attempted = done + Count(TaskLifecycle.FailedState);
                if (attempted > 0)
                {
                    var successRate = done * 100.0 / attempted;
                    sb.AppendLine();
                    sb.AppendLine($"**Success Rate:** {successRate:F0}% ({done}/{attempted} attempted)");
                }

                // Priority breakdown
                var byPriority = tasks.GroupBy(t => t.Priority).OrderByDescending(g => g.Key).ToList();
                if (byPriority.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("## By Priority");
                    sb.AppendLine("| Priority | Total | Done | Working | Failed |");
                    sb.AppendLine("|----------|-------|------|---------|--------|");
                    foreach (var group in byPriority)
                    {
                        var gDone = group.Count(t => t.Status == TaskStatus.Done);
                        var gWorking = group.Count(t => t.Status == TaskStatus.Working || t.Status == TaskStatus.NotInitialized);
                        var gFailed = group.Count(t => t.Status == TaskStatus.Failed);
                        sb.AppendLine($"| {group.Key} | {group.Count()} | {gDone} | {gWorking} | {gFailed} |");
                    }
                }

                if (areas.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("## By Area");
                    sb.AppendLine("| Area | Total | Done | % |");
                    sb.AppendLine("|------|-------|------|---|");

                    foreach (var area in areas)
                    {
                        var areaTasks = area.Tasks;
                        if (areaTasks.Count == 0) continue;
                        var areaDone = areaTasks.Count(t => t.Status == TaskStatus.Done);
                        var areaPercent = areaTasks.Count > 0 ? areaDone * 100.0 / areaTasks.Count : 0;
                        sb.AppendLine($"| {area.Area} | {areaTasks.Count} | {areaDone} | {areaPercent:F0}% |");
                    }
                }

                // Timeline
                sb.AppendLine();
                sb.AppendLine("## Timeline");
                if (project.Timestamps.CreatedAt != default)
                    sb.AppendLine($"- **Created:** {project.Timestamps.CreatedAt:yyyy-MM-dd HH:mm}");
                if (project.Timestamps.AnalyzedAt.HasValue)
                    sb.AppendLine($"- **Analyzed:** {project.Timestamps.AnalyzedAt:yyyy-MM-dd HH:mm}");
                if (project.Timestamps.LastProcessedAt.HasValue)
                    sb.AppendLine($"- **Last Processed:** {project.Timestamps.LastProcessedAt:yyyy-MM-dd HH:mm}");

                return sb.ToString();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error getting project progress: {ex.Message}";
            }
        }

        private string ExecuteAll(CancellationToken cancellationToken)
        {
            try
            {
                var projects = _projects.All;
                if (projects.Count == 0)
                    return "No projects found.";

                var sb = new StringBuilder();
                sb.AppendLine($"# All Projects Progress ({projects.Count} projects)\n");
                sb.AppendLine("| Project | Status | Exec | Tasks | Done | Failed | Progress |");
                sb.AppendLine("|---------|--------|------|-------|------|--------|----------|");

                var totalTasks = 0;
                var totalDone = 0;
                var totalFailed = 0;
                var unreadable = new List<string>();

                foreach (var project in projects.OrderByDescending(p => p.Timestamps.UpdatedAt))
                {
                    var areas = AreasOf(project, cancellationToken);
                    if (ProjectTasks.UnreadableNote(areas) is { Length: > 0 } note)
                        unreadable.Add($"{project.Name}: {note}");
                    var tasks = areas.SelectMany(a => a.Tasks).ToList();
                    var done = tasks.Count(t => t.Status == TaskStatus.Done);
                    var failed = tasks.Count(t => t.Status == TaskStatus.Failed);
                    var percent = tasks.Count > 0 ? (done * 100.0 / tasks.Count) : 0;

                    totalTasks += tasks.Count;
                    totalDone += done;
                    totalFailed += failed;

                    var progressBar = tasks.Count > 0
                        ? $"{'█'.ToString().PadRight((int)(percent / 10), '█')}{'░'.ToString().PadRight(10 - (int)(percent / 10), '░')} {percent:F0}%"
                        : "N/A";

                    sb.AppendLine($"| {Truncate(project.Name, 18)} | {project.Status} | {project.ExecutionState} | {tasks.Count} | {done} | {failed} | {progressBar} |");
                }

                // Totals
                var totalPercent = totalTasks > 0 ? (totalDone * 100.0 / totalTasks) : 0;
                sb.AppendLine();
                sb.AppendLine($"**Totals:** {totalTasks} tasks, {totalDone} done ({totalPercent:F0}%), {totalFailed} failed");
                foreach (var note in unreadable)
                    sb.AppendLine(note);

                // Check for projects in Prototype status
                var prototypeProjects = projects.Where(p => p.Status == ProjectStatus.Prototype).ToList();
                if (prototypeProjects.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("⚠️ **Projects awaiting approval:**");
                    foreach (var proj in prototypeProjects)
                    {
                        sb.AppendLine($"   - {proj.Name}");
                    }
                    sb.AppendLine();
                    sb.AppendLine("💡 Use the `approve_specification` tool to approve these projects for processing.");
                }

                return sb.ToString();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error getting project summary: {ex.Message}";
            }
        }

        private List<AreaTasks> AreasOf(Models.Projects.Project project, CancellationToken cancellationToken) =>
            ProjectTasks.Areas(_drakeFactory, project, cancellationToken, _projectsPath);

        private Models.Projects.Project? FindProject(string projectIdOrName) => _projects.Find(projectIdOrName);

        private static string Truncate(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;
            return text[..(maxLength - 3)] + "...";
        }
    }
}
