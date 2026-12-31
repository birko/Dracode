using System.Text;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// The first reply of an analysis made in parts (TASK-329): everything but the tasks, with the areas' scopes and the
    /// specification's requirements, which the area replies cover.
    /// </summary>
    public class WyvernOutline
    {
        public string ProjectName { get; set; } = "";
        public List<WyvernQuestion> Questions { get; set; } = new();
        public List<string> Constraints { get; set; } = new();
        public List<string> OutOfScope { get; set; } = new();
        public ProjectStructure? Structure { get; set; }
        public List<OutlineArea> Areas { get; set; } = new();
        public List<string> Requirements { get; set; } = new();
        public string EstimatedComplexity { get; set; } = "medium";
    }

    /// <summary>An area of <see cref="WyvernOutline"/>: its name and what its tasks build.</summary>
    public class OutlineArea
    {
        public string Name { get; set; } = "";
        public string Scope { get; set; } = "";
    }

    /// <summary>
    /// One area's reply in an analysis made in parts: its tasks and the requirements they cover. An area written in
    /// batches (TASK-331) says in <see cref="More"/> whether it has tasks left after this batch.
    /// </summary>
    public class AreaTasksPart
    {
        public List<WyvernTask> Tasks { get; set; } = new();
        public Dictionary<string, string> RequirementsCoverage { get; set; } = new();
        public bool More { get; set; }
    }

    /// <summary>The reply for requirements no area covered: tasks placed in the plan's areas.</summary>
    public class GapTasksPart
    {
        public List<WorkArea> Areas { get; set; } = new();
        public Dictionary<string, string> RequirementsCoverage { get; set; } = new();
    }

    /// <summary>
    /// Merges an analysis made in parts into one <see cref="WyvernAnalysis"/> (TASK-329), checked as one: task ids unique
    /// across the areas, and the plan's requirements each covered by a task of the whole.
    /// </summary>
    public static class WyvernAnalysisParts
    {
        /// <summary>The analysis the outline starts: everything but the tasks, its areas empty and in the outline's order.</summary>
        public static WyvernAnalysis Start(WyvernOutline outline) => new()
        {
            ProjectName = outline.ProjectName,
            Constraints = outline.Constraints,
            OutOfScope = outline.OutOfScope,
            Structure = outline.Structure,
            EstimatedComplexity = outline.EstimatedComplexity,
            Areas = outline.Areas.Select(a => new WorkArea { Name = a.Name }).ToList(),
        };

        /// <summary>
        /// Adds a part's tasks to <paramref name="areaName"/> (an area not in the plan is added at the end). A task id
        /// already used by another part is renamed (<c>id-2</c>, <c>id-3</c>, …), and the part's own dependencies and
        /// coverage follow the rename; the part's coverage joins the analysis's, an earlier entry standing.
        /// </summary>
        public static void Add(WyvernAnalysis analysis, string areaName, IReadOnlyList<WyvernTask> tasks,
            IReadOnlyDictionary<string, string> coverage) =>
            Add(analysis, [new WorkArea { Name = areaName, Tasks = tasks.ToList() }], coverage);

        /// <summary>
        /// Adds a reply of several areas. Its ids are settled over the whole reply before any area joins, so its coverage and
        /// dependencies name the tasks it meant (TASK-387).
        /// </summary>
        public static void Add(WyvernAnalysis analysis, IReadOnlyList<WorkArea> areas, IReadOnlyDictionary<string, string> coverage)
        {
            (coverage, _) = SettleIds(areas, coverage, analysis.Areas.SelectMany(a => a.Tasks).Select(t => t.Id), _ => null);
            foreach (var added in areas)
            {
                var area = analysis.Areas.FirstOrDefault(a => a.Name.Equals(added.Name, StringComparison.OrdinalIgnoreCase));
                if (area == null)
                    analysis.Areas.Add(area = new WorkArea { Name = added.Name });
                area.Tasks.AddRange(added.Tasks);
            }

            foreach (var (requirement, ids) in coverage)
            {
                var key = analysis.RequirementsCoverage.Keys.FirstOrDefault(k => Same(k, requirement)) ?? requirement.Trim();
                if (!analysis.RequirementsCoverage.ContainsKey(key) || !IsCovered(analysis, analysis.RequirementsCoverage[key]))
                    analysis.RequirementsCoverage[key] = ids;
            }
            analysis.TotalTasks = analysis.Areas.Sum(a => a.Tasks.Count);
        }

        /// <summary>
        /// Gives each task of a reply an id of its own (TASK-387), changing the tasks in place. A task that is one of the
        /// project's already (<paramref name="known"/> names it) takes that task's id; an id <paramref name="taken"/> or used
        /// earlier in the reply by another task is renamed (<c>id-2</c>, <c>id-3</c>, …); a task written twice stays once.
        /// Dependencies and coverage follow: an id used in two areas means, inside each, that area's own task.
        /// Returns the coverage, and what was changed, for the log.
        /// </summary>
        public static (Dictionary<string, string> Coverage, List<string> Changes) SettleIds(IReadOnlyList<WorkArea> areas,
            IReadOnlyDictionary<string, string>? coverage, IEnumerable<string> taken, Func<WyvernTask, string?> known)
        {
            var ids = StringComparer.OrdinalIgnoreCase;
            var used = new HashSet<string>(taken, ids);
            var reserved = new HashSet<string>(used.Concat(areas.SelectMany(a => a.Tasks).Select(t => t.Id ?? "")), ids);
            var first = new Dictionary<string, (string Id, WyvernTask Task, WorkArea Area)>(ids);
            var placed = new HashSet<string>(ids);
            var ofArea = areas.ToDictionary(a => a, _ => new Dictionary<string, string>(ids));
            var changes = new List<string>();

            foreach (var area in areas)
            {
                foreach (var task in area.Tasks.ToList())
                {
                    var given = task.Id ??= ""; // a reply may say null
                    var repeated = first.TryGetValue(given, out var earlier);
                    var existing = known(task);
                    var id = existing ?? (repeated || used.Contains(given) || string.IsNullOrWhiteSpace(given) ? Free(given) : given);

                    if (existing != null ? placed.Contains(existing)
                        : repeated && earlier.Task.Name == task.Name && earlier.Task.Description == task.Description)
                    {
                        area.Tasks.Remove(task);
                        changes.Add($"[{given}] {task.Name}: written twice, kept once");
                        if (existing != null) first.TryAdd(given, (existing, task, area));
                        continue;
                    }
                    if (!repeated)
                        first[given] = (id, task, area);
                    else if (earlier.Area != area)
                        ofArea[area].TryAdd(given, id);
                    if (!id.Equals(given, StringComparison.OrdinalIgnoreCase))
                        changes.Add(existing != null
                            ? $"[{given}] {task.Name}: already there as [{existing}]"
                            : $"[{given}] {task.Name}: the id is another task's, renamed to [{id}]");
                    task.Id = id;
                    used.Add(id);
                    placed.Add(id);
                }
            }

            foreach (var area in areas)
                foreach (var task in area.Tasks)
                    task.Dependencies = (task.Dependencies ?? []).OfType<string>().Select(d => DependencyOf(task, d, ofArea[area])).OfType<string>().Distinct(ids).ToList();

            return ((coverage ?? new Dictionary<string, string>()).ToDictionary(c => c.Key, c => string.Join(", ", Ids(c.Value).Select(id => first.TryGetValue(id, out var f) ? f.Id : id))),
                changes);

            string Free(string id)
            {
                var name = string.IsNullOrWhiteSpace(id) ? "task" : id;
                var n = 2;
                while (!reserved.Add($"{name}-{n}")) n++;
                return $"{name}-{n}";
            }

            // No task waits for itself: its own id then means the other task that has it, if there is one
            string? DependencyOf(WyvernTask task, string id, Dictionary<string, string> own) =>
                new[] { own.GetValueOrDefault(id), first.TryGetValue(id, out var f) ? f.Id : null, id }
                    .FirstOrDefault(d => d != null && !d.Equals(task.Id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The plan's requirements no task of the analysis covers: absent from its coverage, or mapped only to ids that
        /// are no task of it.
        /// </summary>
        public static List<string> Uncovered(WyvernAnalysis analysis, IEnumerable<string> requirements) =>
            requirements.Where(r => !string.IsNullOrWhiteSpace(r))
                .Where(r => !analysis.RequirementsCoverage.Any(c => Same(c.Key, r) && IsCovered(analysis, c.Value)))
                .ToList();

        /// <summary>The plan as the area replies are given it: the areas with their scopes, the constraints and the requirements.</summary>
        public static string PlanText(WyvernOutline outline)
        {
            var text = new StringBuilder();
            text.AppendLine("Areas, in order:");
            foreach (var area in outline.Areas)
                text.AppendLine($"- {area.Name}: {area.Scope}");
            if (outline.Constraints.Count > 0)
            {
                text.AppendLine().AppendLine("Constraints:");
                foreach (var c in outline.Constraints) text.AppendLine($"- {c}");
            }
            if (outline.OutOfScope.Count > 0)
            {
                text.AppendLine().AppendLine("Out of scope (no tasks for these):");
                foreach (var o in outline.OutOfScope) text.AppendLine($"- {o}");
            }
            if (outline.Requirements.Count > 0)
            {
                text.AppendLine().AppendLine("Requirements:");
                foreach (var r in outline.Requirements) text.AppendLine($"- {r}");
            }
            return text.ToString().TrimEnd();
        }

        /// <summary>The tasks written so far, one line each, for the next reply to depend on and not reuse.</summary>
        public static string WrittenText(WyvernAnalysis analysis) => string.Join("\n",
            analysis.Areas.SelectMany(a => a.Tasks.Select(t => $"- [{t.Id}] {t.Name} ({a.Name})")));

        private static bool IsCovered(WyvernAnalysis analysis, string ids)
        {
            var taskIds = new HashSet<string>(analysis.Areas.SelectMany(a => a.Tasks).Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
            return Ids(ids).Any(taskIds.Contains);
        }

        private static IEnumerable<string> Ids(string ids) =>
            (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
