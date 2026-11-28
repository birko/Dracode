using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The lifecycle layer at a project's repository root (TASK-213, FEATURE-078 D4), kept as the lifecycle skills keep it:
    /// <c>README.md</c>, <c>AGENTS.md</c> and <c>CHANGELOG.md</c> are seeded once when missing and then belong to the
    /// project (only <c>AGENTS.md</c>'s marked conventions block is re-rendered from Wyrm's records, TASK-215);
    /// <c>docs/features/</c> is rendered from the specification's features on every refresh, unless the repository has
    /// a features folder of its own (one without KoboldLair's <c>.koboldlair</c> marker). Anything the repository already
    /// has is left as it is, so an imported project gets only what it lacks. The plan itself is TASK-212's rendering.
    /// </summary>
    public static partial class ProjectLayer
    {
        public const string Marker = ".koboldlair";
        private const string BlockStart = "<!-- koboldlair:conventions -->";
        private const string BlockEnd = "<!-- /koboldlair:conventions -->";
        private const string Notice = "<!-- Rendered by KoboldLair from the specification. Do not edit: changes go through the KoboldLair UI or Dragon. -->";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private sealed class FeatureIds
        {
            public string Note { get; set; } = "Rendered by KoboldLair from the specification's features. Do not edit this folder.";
            public Dictionary<string, string> Features { get; set; } = new();
        }

        /// <summary>
        /// Brings the layer at <paramref name="repoRoot"/> up to date and returns the files it wrote or removed, relative to
        /// the root with forward slashes (what a commit of the layer takes); empty when nothing changed.
        /// </summary>
        /// <param name="specification">The specification's text, for the README's opening.</param>
        /// <param name="planLocation">
        /// Where the rendered plan is in the repository (<c>tasks/</c>), or null when KoboldLair keeps it outside the
        /// repository (an imported project): no local path is written into someone's repository.
        /// </param>
        public static async Task<IReadOnlyList<string>> ApplyAsync(string repoRoot, string projectName, string? specification,
            IReadOnlyList<Feature> features, ProjectConventionsDocument conventions, string? planLocation)
        {
            var changed = new List<string>();
            async Task Write(string relative, string content)
            {
                var path = Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path) && await File.ReadAllTextAsync(path) == content) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content);
                changed.Add(relative);
            }
            bool Exists(string relative) => File.Exists(Path.Combine(repoRoot, relative));

            if (!Exists("README.md"))
                await Write("README.md", Readme(projectName, specification, planLocation));
            if (!Exists("CHANGELOG.md"))
                await Write("CHANGELOG.md", Changelog);
            if (!Exists("AGENTS.md"))
                await Write("AGENTS.md", Guide(projectName, conventions, planLocation));
            else
            {
                var guide = await File.ReadAllTextAsync(Path.Combine(repoRoot, "AGENTS.md"));
                var start = guide.IndexOf(BlockStart, StringComparison.Ordinal);
                var end = guide.IndexOf(BlockEnd, StringComparison.Ordinal);
                if (start >= 0 && end > start) // a guide without the markers is its owner's alone
                    await Write("AGENTS.md", guide[..start] + ConventionsBlock(conventions) + guide[(end + BlockEnd.Length)..]);
            }

            await RenderFeaturesAsync(repoRoot, features, changed, Write);
            return changed;
        }

        private static async Task RenderFeaturesAsync(string repoRoot, IReadOnlyList<Feature> features, List<string> changed,
            Func<string, string, Task> write)
        {
            var folder = Path.Combine(repoRoot, "docs", "features");
            var markerPath = Path.Combine(folder, Marker);
            if (Directory.Exists(folder) && !File.Exists(markerPath))
                return; // the repository's own features folder

            var ids = File.Exists(markerPath)
                ? (Deserialize(await File.ReadAllTextAsync(markerPath)) ?? new FeatureIds())
                : new FeatureIds();
            foreach (var feature in features)
                if (!ids.Features.ContainsKey(feature.Id))
                {
                    var next = ids.Features.Values.Select(v => int.TryParse(v.Split('-').ElementAtOrDefault(1), out var n) ? n : 0)
                        .DefaultIfEmpty(0).Max() + 1;
                    ids.Features[feature.Id] = $"FEATURE-{next:D3}-{Slug(feature.Name)}";
                }

            var index = new StringBuilder();
            index.AppendLine("# Features");
            index.AppendLine();
            index.AppendLine(Notice);
            index.AppendLine();
            index.AppendLine("| Feature | Name | Status |");
            index.AppendLine("|---------|------|--------|");
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var feature in features)
            {
                var dir = ids.Features[feature.Id];
                var id = string.Join('-', dir.Split('-').Take(2));
                kept.Add(dir);
                index.AppendLine($"| [{id}]({dir}/idea.md) | {feature.Name.Replace("|", "\\|")} | {feature.Status} |");
                await write($"docs/features/{dir}/idea.md", Idea(id, feature));
                if (feature.Decisions.Count > 0)
                    await write($"docs/features/{dir}/decisions.md", Decisions(id, feature));
            }
            if (features.Count == 0) index.AppendLine("| — | No features yet | |");
            await write("docs/features/README.md", index.ToString());
            await write($"docs/features/{Marker}", JsonSerializer.Serialize(ids, Json));

            // A feature the specification no longer has: its rendered folder goes
            foreach (var dir in Directory.EnumerateDirectories(folder, "FEATURE-*"))
                if (!kept.Contains(Path.GetFileName(dir)))
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                        changed.Add(Path.GetRelativePath(repoRoot, file).Replace('\\', '/'));
                    Directory.Delete(dir, recursive: true);
                }
        }

        private static string Idea(string id, Feature feature)
        {
            var text = new StringBuilder();
            text.AppendLine("---");
            text.AppendLine($"id: {id}");
            text.AppendLine($"status: {feature.Status.ToString().ToLowerInvariant()}");
            text.AppendLine($"priority: {feature.Priority}");
            text.AppendLine("---");
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"# {feature.Name}");
            text.AppendLine();
            text.AppendLine(string.IsNullOrWhiteSpace(feature.Description) ? "No description yet." : feature.Description);
            if (feature.AcceptanceCriteria.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("## Acceptance criteria");
                text.AppendLine();
                foreach (var c in feature.AcceptanceCriteria) text.AppendLine($"- {c}");
            }
            if (feature.UserStories.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("## User stories");
                text.AppendLine();
                foreach (var s in feature.UserStories) text.AppendLine($"- {s}");
            }
            return text.ToString();
        }

        /// <summary>The feature's decision ledger as the lifecycle skills keep it (TASK-214): a table of current forms, then the history.</summary>
        private static string Decisions(string id, Feature feature)
        {
            static string Cell(string? text) => (text ?? "").Replace("|", "\\|").Replace("\n", " ");
            static string State(FeatureDecisionState state) => state.ToString().ToLowerInvariant();
            var text = new StringBuilder();
            text.AppendLine("---");
            text.AppendLine($"id: {id}");
            text.AppendLine("---");
            text.AppendLine(Notice);
            text.AppendLine();
            text.AppendLine($"# {feature.Name}: decisions");
            text.AppendLine();
            text.AppendLine("Only approved and changed decisions are built.");
            text.AppendLine();
            text.AppendLine("| # | Decision | State | Why |");
            text.AppendLine("|---|----------|-------|-----|");
            foreach (var d in feature.Decisions)
            {
                var why = d.State == FeatureDecisionState.Proposed ? (d.Recommendation is { } r ? $"recommended: {r}" : "") : d.Reason;
                text.AppendLine($"| {d.Id} | {Cell(d.Text)} | {State(d.State)} | {Cell(why)} |");
            }
            var history = feature.Decisions.SelectMany(d => d.History.Select(h => (d.Id, h))).OrderBy(x => x.h.At).ToList();
            if (history.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("## History");
                text.AppendLine();
                foreach (var (decisionId, h) in history)
                    text.AppendLine($"- {h.At:yyyy-MM-dd} {decisionId}: {State(h.From)} → {State(h.To)} — {h.Reason}" +
                                    (h.FormerText != null ? $" (was: {h.FormerText})" : ""));
            }
            return text.ToString();
        }

        private static string Readme(string projectName, string? specification, string? planLocation)
        {
            var opening = Opening(specification);
            var plan = planLocation != null ? $"Its plan is in `{planLocation}`" : "KoboldLair keeps its plan";
            return $"# {projectName}\n\n{(opening.Length > 0 ? opening + "\n\n" : "")}" +
                   $"This project is built with KoboldLair. {plan}; its features are in `docs/features/`.\n";
        }

        private static string Guide(string projectName, ProjectConventionsDocument conventions, string? planLocation) =>
            $"# {projectName} — guide for agents\n\n" +
            "Read this before changing the project.\n\n" +
            ConventionsBlock(conventions) + "\n\n" +
            "## The plan\n\n" +
            (planLocation != null
                ? $"The plan is in `{planLocation}`, rendered by KoboldLair from its records: do not edit it. "
                : "KoboldLair keeps the plan for this project; see it in KoboldLair. ") +
            "Features are in `docs/features/`; changes go through the KoboldLair UI or Dragon.\n";

        private static string ConventionsBlock(ProjectConventionsDocument conventions)
        {
            var text = new StringBuilder();
            text.AppendLine(BlockStart);
            text.AppendLine("## Conventions");
            text.AppendLine();
            text.AppendLine("_Recorded by Wyrm from the specification and kept up to date by KoboldLair; this block is rewritten, so edit outside it._");
            void Section(string kind, string title)
            {
                var entries = conventions.Entries.Where(e => e.Kind == kind && e.Status == ProjectConventions.Active).ToList();
                text.AppendLine();
                text.AppendLine($"### {title}");
                text.AppendLine();
                if (entries.Count == 0) text.AppendLine("None recorded.");
                foreach (var e in entries) text.AppendLine($"- {e.Id}: {e.Text}");
            }
            Section("convention", "Rules");
            Section("term", "Vocabulary");
            Section("decision", "Hard-to-reverse choices");
            text.Append(BlockEnd);
            return text.ToString();
        }

        private const string Changelog =
            "# Changelog\n\nAll notable changes to this project are recorded here.\n" +
            "The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).\n\n## [Unreleased]\n";

        /// <summary>The specification's first paragraph after its title.</summary>
        private static string Opening(string? specification)
        {
            if (string.IsNullOrWhiteSpace(specification)) return "";
            var paragraphs = Regex.Split(specification.Replace("\r\n", "\n").Trim(), @"\n\s*\n");
            return paragraphs.Select(p => p.Trim()).FirstOrDefault(p => p.Length > 0 && !p.StartsWith('#') && !p.StartsWith('-')) ?? "";
        }

        private static FeatureIds? Deserialize(string json)
        {
            try { return JsonSerializer.Deserialize<FeatureIds>(json); }
            catch (JsonException) { return null; }
        }

        private static string Slug(string text)
        {
            var slug = NonWord().Replace(text.ToLowerInvariant(), "-").Trim('-');
            if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
            return slug.Length == 0 ? "untitled" : slug;
        }

        [GeneratedRegex(@"[^a-z0-9]+")]
        private static partial Regex NonWord();
    }
}
