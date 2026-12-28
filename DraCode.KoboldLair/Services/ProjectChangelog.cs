using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Tasks;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// A merged feature's entry in the project's changelog (TASK-216, FEATURE-078 D12), in the Keep a Changelog format the
    /// lifecycle layer seeds (<see cref="ProjectLayer"/>): under <c>## [Unreleased]</c>, the feature under <c>### Added</c>
    /// with what was built (its approved and changed decisions when it keeps a ledger, else its done tasks), and its done
    /// fix tasks under <c>### Fixed</c>. A feature merged before its work is all done is marked "(in part)" and lists only its
    /// done tasks; a feature already recorded has its entry rewritten in place, so it says what is built by the last merge.
    /// </summary>
    public static partial class ProjectChangelog
    {
        private const string Unreleased = "## [Unreleased]";
        private static readonly string[] Order = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];

        /// <summary>The changelog with <paramref name="feature"/> recorded; <paramref name="tasks"/> are the project's.</summary>
        public static string Add(string? changelog, Feature feature, IReadOnlyList<TaskRecord> tasks)
        {
            var text = string.IsNullOrWhiteSpace(changelog)
                ? "# Changelog\n\nAll notable changes to this project are documented here.\n" +
                  "The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).\n\n" + Unreleased + "\n"
                : changelog.Replace("\r\n", "\n");
            var lines = text.TrimEnd('\n').Split('\n').ToList();

            var start = lines.FindIndex(l => l.Trim().Equals(Unreleased, StringComparison.OrdinalIgnoreCase));
            if (start < 0)
            {
                // Above the first release, or at the end of a changelog with none
                var firstRelease = lines.FindIndex(l => l.StartsWith("## ", StringComparison.Ordinal));
                start = firstRelease < 0 ? lines.Count : firstRelease;
                var inserted = new List<string> { Unreleased, "" };
                if (start == lines.Count && lines.Count > 0 && lines[^1].Length > 0) inserted.Insert(0, "");
                lines.InsertRange(start, inserted);
                if (start > 0 && lines[start - 1].Length > 0) lines.Insert(start++, "");
            }
            var end = lines.FindIndex(start + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
            if (end < 0) end = lines.Count;

            var featureTasks = tasks.Where(t => t.FeatureId == feature.Id).ToList();
            var featureTaskIds = featureTasks.Select(t => t.Id).ToHashSet();
            var done = featureTasks.Where(t => t.Status == TaskStatus.Done && t.FixesTaskId == null).ToList();
            // A feature merged before all its work is done claims only what is done (TASK-216)
            var whole = featureTasks.All(t => t.FixesTaskId != null || t.Status is TaskStatus.Done or TaskStatus.Cancelled);
            var built = whole && FeatureLedger.Buildable(feature) is { } decisions
                ? decisions.Select(d => d.Text)
                : done.Select(t => ProjectPlanRenderer.Title(t.Task));
            var name = $"- **{feature.Name}**";
            var heading = whole ? name : name + " (in part)";
            var summary = Summary(feature.Description);
            var added = new List<string> { summary.Length > 0 ? $"{heading}: {summary}" : heading };
            added.AddRange(built.Where(b => b.Length > 0).Select(b => $"  - {b}"));

            // A feature already recorded: its entry is rewritten in place, so a later merge says what is built now
            var at = Enumerable.Range(start, end - start).FirstOrDefault(i => IsEntryOf(lines[i], name), -1);
            if (at >= 0)
            {
                var last = at;
                while (last + 1 < end && lines[last + 1].StartsWith("  ", StringComparison.Ordinal)) last++;
                lines.RemoveRange(at, last - at + 1);
                lines.InsertRange(at, added);
                end += added.Count - (last - at + 1);
            }
            else
                end = AddToSubsection(lines, start, end, "Added", added);

            var section = lines.Skip(start).Take(end - start).ToHashSet();
            var fixedLines = tasks
                .Where(t => t.Status == TaskStatus.Done && t.FixesTaskId != null && featureTaskIds.Contains(t.FixesTaskId))
                .Select(t => $"- {feature.Name}: {FixText(t.Task)}")
                .Where(l => !section.Contains(l))
                .ToList();
            if (fixedLines.Count > 0)
                AddToSubsection(lines, start, end, "Fixed", fixedLines);
            return string.Join('\n', lines) + "\n";
        }

        private static bool IsEntryOf(string line, string name) =>
            line == name || line.StartsWith(name + ":", StringComparison.Ordinal) || line.StartsWith(name + " (in part)", StringComparison.Ordinal);

        /// <summary>Appends <paramref name="entries"/> to the section's <c>### name</c>, made in the standard order if missing. Returns the section's new end.</summary>
        private static int AddToSubsection(List<string> lines, int start, int end, string name, List<string> entries)
        {
            var at = lines.FindIndex(start + 1, end - start - 1, l => l.Trim() == $"### {name}");
            if (at >= 0)
            {
                // After its last entry line, before the blank line or heading that ends it
                var last = at;
                for (var i = at + 1; i < end && !lines[i].StartsWith("#", StringComparison.Ordinal); i++)
                    if (lines[i].Length > 0) last = i;
                if (last == at) { lines.Insert(++last, ""); end++; }
                lines.InsertRange(last + 1, entries);
                return end + entries.Count;
            }

            // A new subsection, before the first one that comes after it in the standard order
            var rank = Array.IndexOf(Order, name);
            var before = Enumerable.Range(start + 1, end - start - 1)
                .FirstOrDefault(i => lines[i].StartsWith("### ", StringComparison.Ordinal)
                                     && Array.IndexOf(Order, lines[i][4..].Trim()) is var r && (r > rank || r < 0), end);
            while (before > start + 1 && lines[before - 1].Length == 0) before--;
            var block = new List<string> { "", $"### {name}", "" };
            block.AddRange(entries);
            if (before < lines.Count && lines[before].Length > 0) block.Add("");
            lines.InsertRange(before, block);
            return end + block.Count;
        }

        /// <summary>The first line of a description, up to its first sentence, without its full stop.</summary>
        private static string Summary(string description)
        {
            var line = description.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            var sentence = line.IndexOf(". ", StringComparison.Ordinal);
            line = (sentence > 0 ? line[..sentence] : line).TrimEnd('.').Trim();
            if (line.Length <= MaxSummary)
                return line;
            // A long one keeps its lead: up to its first colon, semicolon or dash, else its words up to the limit
            var lead = new[] { ": ", "; ", " — ", " - " }.Select(s => line.IndexOf(s, StringComparison.Ordinal))
                .Where(i => i >= 20).DefaultIfEmpty(-1).Min();
            if (lead > 0 && lead <= MaxSummary)
                return line[..lead];
            var cut = line.LastIndexOf(' ', MaxSummary);
            return line[..(cut > 0 ? cut : MaxSummary)].TrimEnd(',', ';') + "…";
        }

        private const int MaxSummary = 120;

        /// <summary>What a fix task fixed: the part after "fail (kind):" in its first line, else its title.</summary>
        private static string FixText(string task)
        {
            var first = task.Split('\n')[0];
            var match = FixClause().Match(first);
            return match.Success ? match.Groups[1].Value.Trim().TrimEnd('.') : ProjectPlanRenderer.Title(task);
        }

        [GeneratedRegex(@"fail \([^)]*\):\s*(.+)$")]
        private static partial Regex FixClause();
    }
}
