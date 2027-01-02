using System.Text;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Services
{
    /// <summary>What the acceptance check found (TASK-025).</summary>
    /// <param name="Unmet">Promises the work demonstrably broke, each with its evidence: the task is not done.</param>
    /// <param name="NeedsHuman">What no machine could settle; a person approves or rejects (FEATURE-031 D4).</param>
    /// <param name="Checked">What was checked and held.</param>
    /// <param name="Advisory">What advisory checkers noted (TASK-266): never keeps the task from Done.</param>
    /// <param name="Criteria">
    /// The task's prose acceptance criteria ("Must implement:", "Acceptance criteria:"), not yet judged (TASK-268): the
    /// intent check settles them; left unsettled, they go to a person (FEATURE-031 D4, D6).
    /// </param>
    public sealed record AcceptanceResult(IReadOnlyList<string> Unmet, IReadOnlyList<string> NeedsHuman, IReadOnlyList<string> Checked,
        IReadOnlyList<string>? Advisory = null, IReadOnlyList<string>? Criteria = null)
    {
        public bool Passed => Unmet.Count == 0 && NeedsHuman.Count == 0 && CriteriaToJudge.Count == 0;

        /// <summary>The criteria still to judge, none when absent.</summary>
        public IReadOnlyList<string> CriteriaToJudge => Criteria ?? [];

        /// <summary>The advisory findings, none when absent.</summary>
        public IReadOnlyList<string> AdvisoryFindings => Advisory ?? [];
    }

    /// <summary>
    /// Holds a finished task to what its own description promises (TASK-025, FEATURE-031 D2), in the shape Wyvern writes
    /// it: target file paths, a "Must implement:" / "Acceptance criteria:" list, and an "Exports:" clause. A missing or
    /// empty target file fails. A declared export fails only when its target file exists, the clause parsed, and the name
    /// is nowhere in the workspace. A name found only in another file, a clause that will not parse, and every prose
    /// criterion go to a person. Stateless; reads the workspace only.
    /// </summary>
    public sealed partial class TaskAcceptanceService
    {
        private const string CodeExtensions =
            "ts|tsx|js|jsx|mjs|cjs|cs|py|php|java|kt|go|rs|cpp|cc|c|h|hpp|css|scss|less|html|vue|svelte|rb|swift|sql|sh|json|yml|yaml|md";

        [GeneratedRegex($@"(?<![\w/.\-])((?:\.?\.?/)?(?:[\w.\-]+/)*[\w\-]+(?:\.[\w\-]+)*\.(?:{CodeExtensions}))(?![\w])", RegexOptions.IgnoreCase)]
        private static partial Regex PathToken();

        // "Node.js" and its kind name a framework, not a file
        [GeneratedRegex(@"^(Node|Vue|Next|Nuxt|Express|Three|Chart|Moment|Socket|Angular|React|Ember|Backbone|Alpine|Solid|Svelte|Deno|Bun|Nest)\.js$", RegexOptions.IgnoreCase)]
        private static partial Regex FrameworkName();

        [GeneratedRegex(@"\b(Must implement|Acceptance criteria|Criteria|Constraints|Exports|Public API|Depends on|Notes?)\s*:", RegexOptions.IgnoreCase)]
        private static partial Regex ClauseLabel();

        [GeneratedRegex(@"^\s*([A-Za-z_$][\w$]*)\s*(.*)$", RegexOptions.Singleline)]
        private static partial Regex LeadingName();

        [GeneratedRegex(@"^(class|interface|enum|type|struct|record|function|module|component|hook|const)\b", RegexOptions.IgnoreCase)]
        private static partial Regex KindWord();

        [GeneratedRegex(@"\bwith\s+([A-Za-z_$][\w$]*)", RegexOptions.IgnoreCase)]
        private static partial Regex WithMember();

        /// <summary>
        /// How a reopen's note starts when appended to the task (Drake: "Acceptance check failed (attempt n): …"). The
        /// check reads the description only up to the first one: a note quotes paths and names, and read as part of the
        /// Exports clause it would fail the fixed task again.
        /// </summary>
        public const string ReopenNotePrefix = "Acceptance check failed (attempt";

        /// <summary>
        /// Where an advisory fix task's text quotes the task it tidies (TASK-266). Such a fix is held only to that task's
        /// files still being there: the paths its findings quote (a data file the app writes, say) are no promise, and the
        /// tidied task's exports and prose already passed.
        /// </summary>
        public const string TidiedTaskMarker = "The task it tidies: ";

        public Task<AcceptanceResult> EvaluateAsync(TaskRecord task, string workspacePath, CancellationToken cancellationToken = default)
        {
            var unmet = new List<string>();
            var needsHuman = new List<string>();
            var checkedOk = new List<string>();
            // The full text: title and description (TASK-268), the reopen notes cut off below
            var description = task.FullText ?? "";
            var firstNote = description.IndexOf(ReopenNotePrefix, StringComparison.Ordinal);
            if (firstNote >= 0)
                description = description[..firstNote];
            var tidies = task.FixKind == Orchestrators.Drake.AdvisoryFixKind;
            if (tidies)
            {
                var at = description.IndexOf(TidiedTaskMarker, StringComparison.Ordinal);
                description = at >= 0 ? description[(at + TidiedTaskMarker.Length)..] : "";
            }
            var clauses = Clauses(description);
            var exportsClause = clauses.FirstOrDefault(c => IsExports(c.Label));
            // A task's targets are the files its title and its description's first sentence name (TASK-268): Wyvern opens
            // the description with "Create X (path)", and later sentences name other tasks' files and data files as context
            var targets = tidies ? TargetPaths(description, clauses) : TargetPaths(TargetText(task)).ToList();

            var presentTargets = new List<string>();
            foreach (var target in targets)
            {
                var full = Path.Combine(workspacePath, target);
                if (!File.Exists(full))
                    unmet.Add($"Target file {target} is missing.");
                // An empty __init__.py is a whole Python package marker (TASK-268, seen live)
                else if (new FileInfo(full).Length == 0 && !Path.GetFileName(target).Equals("__init__.py", StringComparison.OrdinalIgnoreCase))
                    unmet.Add($"Target file {target} is empty.");
                else
                {
                    presentTargets.Add(target);
                    checkedOk.Add($"Target file {target} exists.");
                }
            }

            // Prose, and an exports clause no text match can settle, are judged like requirements: the intent check settles
            // them, else a person (D4, D6; TASK-268: a full description's "Public API:" is often prose)
            var criteria = new List<string>();
            if (exportsClause != null && !tidies)
                CheckExports(exportsClause.Text, targets, presentTargets, task, workspacePath, unmet, criteria, checkedOk);

            foreach (var clause in clauses.Where(c => IsProse(c.Label) && !tidies))
                criteria.AddRange(SplitItems(clause.Text));

            return Task.FromResult(new AcceptanceResult(unmet, needsHuman, checkedOk, Criteria: criteria));
        }

        private void CheckExports(string clause, List<string> targets, List<string> presentTargets, TaskRecord task,
            string workspacePath, List<string> unmet, List<string> toJudge, List<string> checkedOk)
        {
            var names = new List<string>();
            foreach (var item in SplitItems(clause))
            {
                var match = LeadingName().Match(item);
                if (!match.Success)
                {
                    toJudge.Add($"Exports clause not understood: \"{clause}\"");
                    return;
                }
                names.Add(match.Groups[1].Value);
                var rest = match.Groups[2].Value;
                if (KindWord().IsMatch(rest) && WithMember().Match(rest) is { Success: true } member)
                    names.Add(member.Groups[1].Value);
            }

            // A target that is missing has already failed; its exports are not judged separately
            if (targets.Count > 0 && presentTargets.Count < targets.Count)
                return;

            var searchIn = presentTargets.Count > 0
                ? presentTargets
                : CommittedFiles(task, workspacePath);
            if (searchIn.Count == 0)
            {
                toJudge.Add($"No file to check the exports in: \"{clause}\"");
                return;
            }

            var contents = searchIn.ToDictionary(f => f, f => File.ReadAllText(Path.Combine(workspacePath, f)));
            foreach (var name in names.Distinct())
            {
                if (contents.Any(c => Declares(c.Value, name)))
                {
                    checkedOk.Add($"Export {name} found in {string.Join(", ", searchIn)}.");
                    continue;
                }

                var elsewhere = FindElsewhere(workspacePath, searchIn, name);
                if (elsewhere != null)
                    toJudge.Add($"Export {name} is not in {string.Join(", ", searchIn)} but is declared in {elsewhere}: is that where it belongs?");
                else
                    unmet.Add($"Export {name} is not declared in {string.Join(", ", searchIn)}.");
            }
        }

        /// <summary>
        /// The task's committed files that are in the workspace, relative to it. Git names them from the repository's root, and
        /// the workspace is usually a folder below it (<c>workspace/</c>, an imported project's source folder; TASK-404).
        /// </summary>
        private static List<string> CommittedFiles(TaskRecord task, string workspacePath)
        {
            var root = new DirectoryInfo(workspacePath);
            while (root != null && !Directory.Exists(Path.Combine(root.FullName, ".git")) && !File.Exists(Path.Combine(root.FullName, ".git")))
                root = root.Parent;
            var from = root?.FullName ?? workspacePath;
            return task.OutputFiles
                .Where(f => File.Exists(Path.Combine(from, f)))
                .Select(f => Path.GetRelativePath(workspacePath, Path.Combine(from, f)).Replace('\\', '/'))
                .Where(f => !f.StartsWith("../", StringComparison.Ordinal))
                .ToList();
        }

        private static bool Declares(string content, string name)
        {
            var n = Regex.Escape(name);
            return Regex.IsMatch(content, $@"\b(class|interface|function|def|enum|type|struct|record|const|let|var|val|fun|func|fn)\s+{n}\b")
                || Regex.IsMatch(content, $@"(?<![\w$.]){n}\s*(\(|<|=|:)");
        }

        private static string? FindElsewhere(string workspacePath, List<string> searched, string name)
        {
            var skip = new HashSet<string>(searched.Select(s => Path.GetFullPath(Path.Combine(workspacePath, s))), StringComparer.OrdinalIgnoreCase);
            var extensions = new HashSet<string>(CodeExtensions.Split('|').Select(e => "." + e), StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(workspacePath, "*", SearchOption.AllDirectories))
            {
                if (skip.Contains(Path.GetFullPath(file)) || !extensions.Contains(Path.GetExtension(file))
                    || file.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}")
                    || file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}"))
                    continue;
                if (Declares(File.ReadAllText(file), name))
                    return Path.GetRelativePath(workspacePath, file).Replace('\\', '/');
            }
            return null;
        }

        private sealed record Clause(string Label, string Text, int Start, int Length);

        /// <summary>Each labelled clause, running to the next label or the end.</summary>
        /// <summary>
        /// The files a task's description names as its targets: every path outside its Exports clause, relative, never
        /// leaving the workspace (TASK-025; read by the intent checker too, TASK-218).
        /// </summary>
        public static IReadOnlyList<string> TargetPaths(string description)
        {
            var firstNote = description.IndexOf(ReopenNotePrefix, StringComparison.Ordinal);
            if (firstNote >= 0)
                description = description[..firstNote];
            return TargetPaths(description, Clauses(description));
        }

        /// <summary>
        /// Where a task names the files it makes (TASK-268): its title line, as Wyvern writes "Name (path)"; only a title
        /// naming no file falls back to the description's first sentence. A description also names other tasks' files and
        /// data files as context ("the package skeleton is created by storage-1", "default name todos.json").
        /// </summary>
        internal static string TargetText(TaskRecord task)
        {
            var title = task.Task ?? "";
            var note = title.IndexOf(ReopenNotePrefix, StringComparison.Ordinal);
            if (note >= 0)
                title = title[..note];
            title = title.TrimEnd();
            if (TargetPaths(title).Count > 0)
                return title;
            var description = (task.Description ?? "").Trim();
            var end = FirstSentenceEnd().Match(description);
            return title + "\n" + (end.Success ? description[..(end.Index + 1)] : description);
        }

        // A sentence ends at ". " or a line break; ".py," and "1.2" do not end one
        [GeneratedRegex(@"\.(\s|$)|\n")]
        private static partial Regex FirstSentenceEnd();

        private static List<string> TargetPaths(string description, List<Clause> clauses)
        {
            var exportsClause = clauses.FirstOrDefault(c => IsExports(c.Label));
            var pathText = exportsClause == null ? description : description.Remove(exportsClause.Start, exportsClause.Length);
            return PathToken().Matches(pathText)
                .Select(m => Normalize(m.Groups[1].Value))
                .Where(p => !FrameworkName().IsMatch(p))
                // A path leaving the workspace is not the task's output to judge, and is never read
                .Where(p => !p.Split('/').Contains(".."))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
                // A bare name of a path already named ("adds render.py" beside "todoapp/render.py") is that file (TASK-268)
                is var paths
                ? paths.Where(p => p.Contains('/') || !paths.Any(o => o.Contains('/') && o.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase))).ToList()
                : [];
        }

        private static List<Clause> Clauses(string description)
        {
            var labels = ClauseLabel().Matches(description);
            var clauses = new List<Clause>();
            for (var i = 0; i < labels.Count; i++)
            {
                var start = labels[i].Index;
                var end = i + 1 < labels.Count ? labels[i + 1].Index : description.Length;
                var body = description[(labels[i].Index + labels[i].Length)..end].Trim();
                clauses.Add(new Clause(labels[i].Groups[1].Value, body.TrimEnd('.').Trim(), start, end - start));
            }
            return clauses;
        }

        private static bool IsExports(string label) =>
            label.Equals("Exports", StringComparison.OrdinalIgnoreCase) || label.Equals("Public API", StringComparison.OrdinalIgnoreCase);

        private static bool IsProse(string label) =>
            label.Equals("Must implement", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Acceptance criteria", StringComparison.OrdinalIgnoreCase)
            || label.Equals("Criteria", StringComparison.OrdinalIgnoreCase);

        /// <summary>Splits on commas, semicolons and line breaks outside brackets.</summary>
        private static List<string> SplitItems(string text)
        {
            var items = new List<string>();
            var depth = 0;
            var current = new StringBuilder();
            foreach (var ch in text)
            {
                if (ch is '(' or '<' or '[' or '{') depth++;
                else if (ch is ')' or '>' or ']' or '}') depth = Math.Max(0, depth - 1);

                if (depth == 0 && ch is ',' or ';' or '\n')
                {
                    Flush();
                    continue;
                }
                current.Append(ch);
            }
            Flush();
            return items;

            void Flush()
            {
                var item = current.ToString().Trim().TrimStart('-', '*', ' ').TrimEnd('.').Trim();
                if (item.Length > 0)
                    items.Add(item);
                current.Clear();
            }
        }

        private static string Normalize(string path)
        {
            path = path.Replace('\\', '/');
            while (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            return path.TrimStart('/');
        }
    }
}
