using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>One area's tasks as they stand now; <paramref name="Drake"/> is null when they were read from its file.</summary>
    internal sealed record AreaTasks(string Area, List<TaskRecord> Tasks, Drake? Drake, bool Unreadable = false);

    /// <summary>
    /// The tasks of a project for the council's task tools (TASK-398). A project at work has Drakes for some areas only: a
    /// finished or fully blocked area has none, and reading the files only when there was no Drake at all left it out.
    /// </summary>
    internal static class ProjectTasks
    {
        /// <summary>Every area: from its live Drake, else from its task file. An unreadable file is marked and hides no other area.</summary>
        public static List<AreaTasks> Areas(DrakeFactory? factory, Project project, CancellationToken cancellationToken, string? projectsPath = null)
        {
            var drakes = factory?.GetDrakesByProject(project.Id) ?? [];
            var areas = new List<AreaTasks>();
            foreach (var (area, file) in project.Paths.TaskFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = projectsPath == null || Path.IsPathRooted(file) ? file : Path.Combine(projectsPath, file);
                if (drakes.FirstOrDefault(d => SamePath(d.TaskFilePath, path)) is { } drake)
                {
                    areas.Add(new(area, drake.GetAllTasks(), drake));
                    continue;
                }
                var tracker = new TaskTracker();
                try
                {
                    tracker.LoadFromFile(path);
                    areas.Add(new(area, tracker.GetAllTasks(), null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    areas.Add(new(area, [], null, Unreadable: true));
                }
            }
            areas.AddRange(drakes.Where(d => areas.All(a => a.Drake != d))
                .Select(d => new AreaTasks(Path.GetFileNameWithoutExtension(d.TaskFilePath), d.GetAllTasks(), d)));
            return areas;
        }

        /// <summary>A line naming the areas whose task file could not be read, or an empty string.</summary>
        public static string UnreadableNote(IEnumerable<AreaTasks> areas)
        {
            var names = areas.Where(a => a.Unreadable).Select(a => a.Area).ToList();
            return names.Count == 0 ? "" : $"⚠️ Not counted, their task file could not be read: {string.Join(", ", names)}";
        }

        /// <summary>
        /// The one task <paramref name="reference"/> names in these projects: by its id, at least the first 8 characters of
        /// it (what the lists show), or its tag. When it names several, Error says so; when it names none, both are null.
        /// </summary>
        public static (Project? Project, TaskRecord? Task, string? Error) Find(DrakeFactory factory, IEnumerable<Project> projects,
            string reference, CancellationToken cancellationToken)
        {
            reference = reference.Trim();
            var matches = projects
                .SelectMany(p => Areas(factory, p, cancellationToken).SelectMany(a => a.Tasks).Select(t => (Project: p, Task: t)))
                .Where(m => Matches(m.Task, reference)).ToList();
            if (matches.Where(m => string.Equals(m.Task.Id, reference, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } exact)
                matches = exact;
            return matches.Count switch
            {
                0 => (null, null, null),
                1 => (matches[0].Project, matches[0].Task, null),
                _ => (null, null, $"'{reference}' matches {matches.Count} tasks; give the full id of one:\n" + string.Join("\n",
                    matches.Take(10).Select(m => $"- `{m.Task.Id}` ({m.Project.Name}): {m.Task.Task}")))
            };
        }

        public static bool Matches(TaskRecord task, string reference) =>
            string.Equals(task.Id, reference, StringComparison.OrdinalIgnoreCase) ||
            (reference.Length >= 8 && task.Id.StartsWith(reference, StringComparison.OrdinalIgnoreCase)) ||
            TaskTags.Is(task.Task, reference.Trim('[', ']'));

        private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
