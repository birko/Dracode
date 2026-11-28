using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Tasks;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Renders a project's plan in the standard lifecycle layout (TASK-212, FEATURE-078 D2, D3, D31): in the project's
    /// <c>tasks/</c> folder, beside the per-area lists Drake works from, the project as <c>EPIC-001-&lt;name&gt;/EPIC.md</c>,
    /// each specification feature as a <c>STORY-NNN-&lt;name&gt;/STORY.md</c> (tasks with no feature in "Other work"), each
    /// task as a <c>TASK-NNN-&lt;title&gt;.md</c> carrying its lifecycle state, priority, dependencies, acceptance criteria
    /// and a human test plan, and a <c>README.md</c> dashboard. Numbers and file names are fixed the first time a story
    /// or task is rendered and kept in <c>.plan-ids.json</c>. The rendering is one-way: nothing reads it back (every task
    /// scan takes only <c>*-tasks.md</c>), each file says so, and a file left in the rendered folders is removed.
    /// </summary>
    public static partial class ProjectPlanRenderer
    {
        public const string IdsFile = ".plan-ids.json";
        private const string EpicId = "EPIC-001";
        private const string OtherWork = "other";
        private const string Notice = "<!-- Rendered by KoboldLair from its records. Do not edit: changes go through the KoboldLair UI or Dragon. -->";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private sealed class Ids
        {
            public string? Epic { get; set; }
            public Dictionary<string, string> Stories { get; set; } = new();
            public Dictionary<string, string> Tasks { get; set; } = new();
        }

        /// <summary>
        /// Renders the plan of the project in <paramref name="projectFolder"/> from its <paramref name="features"/> and its
        /// <paramref name="tasks"/> (each with its area), replacing the previous rendering.
        /// </summary>
        public static async Task RenderAsync(string projectFolder, string projectName, IReadOnlyList<Feature> features,
            IReadOnlyList<(string Area, TaskRecord Task)> tasks)
        {
            var root = Path.Combine(projectFolder, "tasks");
            Directory.CreateDirectory(root);
            var ids = await LoadIdsAsync(root);

            ids.Epic ??= $"{EpicId}-{Slug(projectName)}";
            var epicDir = Path.Combine(root, ids.Epic);
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Stories: one per feature that has tasks or exists, then "Other work" for tasks with none
            var featureById = features.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
            string StoryKey(TaskRecord t) => t.FeatureId is { } f && featureById.ContainsKey(f) ? f : OtherWork;
            var storyKeys = features.Select(f => f.Id)
                .Concat(tasks.Any(t => StoryKey(t.Task) == OtherWork) ? [OtherWork] : [])
                .ToList();
            foreach (var key in storyKeys)
                if (!ids.Stories.ContainsKey(key))
                {
                    var name = key == OtherWork ? "Other work" : featureById[key].Name;
                    ids.Stories[key] = $"STORY-{NextNumber(ids.Stories.Values, "STORY"):D3}-{Slug(name)}";
                }
            foreach (var (_, task) in tasks)
                if (!ids.Tasks.ContainsKey(task.Id))
                    ids.Tasks[task.Id] = $"TASK-{NextNumber(ids.Tasks.Values, "TASK"):D3}-{Slug(Title(task.Task))}";

            static string Number(string name) => string.Join('-', name.Split('-').Take(2));
            var numberByTag = tasks.Where(t => TaskTags.Of(t.Task.Task) != null)
                .GroupBy(t => TaskTags.Of(t.Task.Task)!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Number(ids.Tasks[g.First().Task.Id]), StringComparer.OrdinalIgnoreCase);
            var allTasks = tasks.Select(t => t.Task).ToList();

            // Tasks
            foreach (var key in storyKeys)
            {
                var storyDir = Path.Combine(epicDir, ids.Stories[key]);
                Directory.CreateDirectory(storyDir);
                foreach (var (area, task) in tasks.Where(t => StoryKey(t.Task) == key))
                {
                    var path = Path.Combine(storyDir, ids.Tasks[task.Id] + ".md");
                    await File.WriteAllTextAsync(path, RenderTask(task, area, Number(ids.Tasks[task.Id]), Number(ids.Stories[key]),
                        numberByTag, allTasks));
                    written.Add(path);
                }
                var storyPath = Path.Combine(storyDir, "STORY.md");
                await File.WriteAllTextAsync(storyPath, RenderStory(key == OtherWork ? null : featureById[key], Number(ids.Stories[key]),
                    tasks.Where(t => StoryKey(t.Task) == key).Select(t => (Number(ids.Tasks[t.Task.Id]), t.Task)).ToList()));
                written.Add(storyPath);
            }

            var epicPath = Path.Combine(epicDir, "EPIC.md");
            Directory.CreateDirectory(epicDir);
            await File.WriteAllTextAsync(epicPath, RenderEpic(projectName,
                storyKeys.Select(k => (Number(ids.Stories[k]), k == OtherWork ? "Other work" : featureById[k].Name)).ToList(), allTasks));
            written.Add(epicPath);

            RemoveLeftovers(epicDir, written);
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), RenderDashboard(projectName, ids, storyKeys,
                key => key == OtherWork ? "Other work" : featureById[key].Name, tasks, StoryKey));
            await File.WriteAllTextAsync(Path.Combine(root, IdsFile), JsonSerializer.Serialize(ids, Json));
        }

        private static string RenderTask(TaskRecord task, string area, string id, string story,
            IReadOnlyDictionary<string, string> numberByTag, IReadOnlyList<TaskRecord> all)
        {
            var deps = task.Dependencies.Select(d => numberByTag.TryGetValue(d, out var n) ? n : d).ToList();
            var blocked = TaskLifecycle.BlockedReason(task, all);
            var (description, criteria) = SplitCriteria(task.Task);
            var text = new StringBuilder();
            text.AppendLine("---");
            text.AppendLine($"id: {id}");
            text.AppendLine($"parent: {story}");
            text.AppendLine($"status: {TaskLifecycle.State(task.Status)}");
            if (blocked != null) text.AppendLine($"blocked: {blocked}");
            text.AppendLine($"priority: {task.Priority}");
            text.AppendLine($"depends-on: [{string.Join(", ", deps)}]");
            if (TaskTags.Of(task.Task) is { } tag) text.AppendLine($"tag: {tag}");
            text.AppendLine($"area: {area}");
            if (!string.IsNullOrEmpty(task.AssignedAgent)) text.AppendLine($"agent: {task.AssignedAgent}");
            text.AppendLine($"koboldlair-id: {task.Id}");
            text.AppendLine("---");
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"# {Title(task.Task)}");
            text.AppendLine();
            text.AppendLine("## Context");
            text.AppendLine();
            text.AppendLine(description);
            text.AppendLine();
            text.AppendLine("## Acceptance criteria");
            text.AppendLine();
            if (criteria.Count == 0) text.AppendLine("Not recorded.");
            foreach (var c in criteria) text.AppendLine($"- {c}");
            text.AppendLine();
            text.AppendLine("## Human test plan");
            text.AppendLine();
            text.AppendLine("Not written yet.");
            if (!string.IsNullOrEmpty(task.ErrorMessage) && task.Status is TaskStatus.Failed or TaskStatus.Cancelled)
            {
                text.AppendLine();
                text.AppendLine("## Notes");
                text.AppendLine();
                text.AppendLine($"- {task.ErrorMessage}");
            }
            return text.ToString();
        }

        private static string RenderStory(Feature? feature, string id, IReadOnlyList<(string Id, TaskRecord Task)> tasks)
        {
            var text = new StringBuilder();
            text.AppendLine("---");
            text.AppendLine($"id: {id}");
            text.AppendLine($"parent: {EpicId}");
            text.AppendLine($"status: {Rollup(tasks.Select(t => t.Task))}");
            if (feature != null) text.AppendLine($"feature: {feature.Id}");
            text.AppendLine("---");
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"# {feature?.Name ?? "Other work"}");
            text.AppendLine();
            text.AppendLine(feature == null ? "Work not linked to a feature of the specification." : feature.Description);
            if (feature?.AcceptanceCriteria is { Count: > 0 } criteria)
            {
                text.AppendLine();
                text.AppendLine("## Acceptance criteria");
                text.AppendLine();
                foreach (var c in criteria) text.AppendLine($"- {c}");
            }
            text.AppendLine();
            text.AppendLine("## Tasks");
            text.AppendLine();
            if (tasks.Count == 0) text.AppendLine("None yet.");
            foreach (var (taskId, task) in tasks)
                text.AppendLine($"- {taskId} {Title(task.Task)} — {TaskLifecycle.State(task.Status)}");
            return text.ToString();
        }

        private static string RenderEpic(string projectName, IReadOnlyList<(string Id, string Name)> stories, IReadOnlyList<TaskRecord> tasks)
        {
            var text = new StringBuilder();
            text.AppendLine("---");
            text.AppendLine($"id: {EpicId}");
            text.AppendLine($"status: {Rollup(tasks)}");
            text.AppendLine("---");
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"# {projectName}");
            text.AppendLine();
            text.AppendLine("## Stories");
            text.AppendLine();
            foreach (var (id, name) in stories)
                text.AppendLine($"- {id} {name}");
            return text.ToString();
        }

        private static string RenderDashboard(string projectName, Ids ids, IReadOnlyList<string> storyKeys, Func<string, string> storyName,
            IReadOnlyList<(string Area, TaskRecord Task)> tasks, Func<TaskRecord, string> storyKey)
        {
            static string Number(string name) => string.Join('-', name.Split('-').Take(2));
            var all = tasks.Select(t => t.Task).ToList();
            var text = new StringBuilder();
            text.AppendLine($"# {projectName} — plan");
            text.AppendLine();
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"{EpicId} {projectName}: {Rollup(all)}, {all.Count(t => t.Status == TaskStatus.Done)} of {all.Count} tasks done.");
            text.AppendLine("The per-area lists (`*-tasks.md`) beside this folder are what the agents work from.");
            foreach (var key in storyKeys)
            {
                text.AppendLine();
                text.AppendLine($"## {Number(ids.Stories[key])} {storyName(key)}");
                text.AppendLine();
                text.AppendLine("| Task | State | Priority |");
                text.AppendLine("|------|-------|----------|");
                foreach (var (_, task) in tasks.Where(t => storyKey(t.Task) == key))
                {
                    var blocked = TaskLifecycle.BlockedReason(task, all) is { } why ? $" · blocked: {why}" : "";
                    text.AppendLine($"| {Number(ids.Tasks[task.Id])} {Title(task.Task).Replace("|", "\\|")} | {TaskLifecycle.State(task.Status)}{blocked} | {task.Priority} |");
                }
            }
            return text.ToString();
        }

        /// <summary>A story's or the epic's state from its tasks: done when all are done or cancelled, planned when none started.</summary>
        private static string Rollup(IEnumerable<TaskRecord> tasks)
        {
            var list = tasks.ToList();
            if (list.Count > 0 && list.All(t => t.Status is TaskStatus.Done or TaskStatus.Cancelled)) return "done";
            if (list.All(t => t.Status is TaskStatus.Unassigned)) return "planned";
            return "in progress";
        }

        /// <summary>The description without its "Acceptance criteria:" clause, and that clause's items.</summary>
        private static (string Description, List<string> Criteria) SplitCriteria(string text)
        {
            var body = LeadingTag().Replace(text, "").Trim();
            var match = CriteriaClause().Match(body);
            if (!match.Success)
                return (body, new List<string>());
            var criteria = match.Groups[1].Value.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().TrimStart('-', '*', ' ').TrimEnd('.').Trim()).Where(c => c.Length > 0).ToList();
            return (body[..match.Index].Trim().TrimEnd('.') + ".", criteria);
        }

        /// <summary>A task's title: its first line, without its tag and dependency clause.</summary>
        internal static string Title(string text)
        {
            var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            line = DependsOn().Replace(LeadingTag().Replace(line, ""), "");
            var cut = CriteriaClause().Match(line);
            if (cut.Success) line = line[..cut.Index];
            line = line.Trim().TrimEnd('.').Trim();
            var sentence = line.IndexOf(". ", StringComparison.Ordinal);
            return sentence > 0 ? line[..sentence] : line;
        }

        private static int NextNumber(IEnumerable<string> names, string prefix) =>
            names.Select(n => int.TryParse(n.Split('-').ElementAtOrDefault(1), out var v) ? v : 0).DefaultIfEmpty(0).Max() + 1;

        private static string Slug(string text)
        {
            var slug = NonWord().Replace(text.ToLowerInvariant(), "-").Trim('-');
            if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
            return slug.Length == 0 ? "untitled" : slug;
        }

        /// <summary>Removes what the rendered folders hold that this rendering did not write: a hand edit is not kept (D3).</summary>
        private static void RemoveLeftovers(string epicDir, HashSet<string> written)
        {
            foreach (var file in Directory.EnumerateFiles(epicDir, "*", SearchOption.AllDirectories).ToList())
                if (!written.Contains(file))
                    File.Delete(file);
            foreach (var dir in Directory.EnumerateDirectories(epicDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
        }

        private static async Task<Ids> LoadIdsAsync(string root)
        {
            var path = Path.Combine(root, IdsFile);
            if (!File.Exists(path)) return new Ids();
            try { return JsonSerializer.Deserialize<Ids>(await File.ReadAllTextAsync(path)) ?? new Ids(); }
            catch (JsonException) { return new Ids(); }
        }

        [GeneratedRegex(@"^\s*\[[^\]]+\]\s*")]
        private static partial Regex LeadingTag();

        [GeneratedRegex(@"\(depends on:[^)]*\)", RegexOptions.IgnoreCase)]
        private static partial Regex DependsOn();

        [GeneratedRegex(@"acceptance criteria\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex CriteriaClause();

        [GeneratedRegex(@"[^a-z0-9]+")]
        private static partial Regex NonWord();
    }
}
