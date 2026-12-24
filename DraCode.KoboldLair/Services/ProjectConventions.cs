using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Agents;

namespace DraCode.KoboldLair.Services
{
    /// <summary>A project's lasting records (TASK-215, FEATURE-078 D7), as saved in <c>project-conventions.json</c>.</summary>
    public class ProjectConventionsDocument
    {
        public List<ConventionEntry> Entries { get; set; } = new();
    }

    /// <summary>One convention, term or hard-to-reverse choice. Never deleted: a record the specification drops is retired.</summary>
    public class ConventionEntry
    {
        /// <summary><c>CONV-n</c>, <c>TERM-n</c> or <c>DEC-n</c>; stable across analyses.</summary>
        public string Id { get; set; } = "";

        /// <summary><c>convention</c>, <c>term</c> or <c>decision</c>.</summary>
        public string Kind { get; set; } = "";

        public string Text { get; set; } = "";

        /// <summary>The specification line it came from, quoted.</summary>
        public string Source { get; set; } = "";

        /// <summary><c>active</c> or <c>retired</c>.</summary>
        public string Status { get; set; } = ProjectConventions.Active;

        public DateTime RecordedAt { get; set; }
        public DateTime? RetiredAt { get; set; }
        public string? RetiredReason { get; set; }
    }

    /// <summary>
    /// Wyrm's lasting project records (TASK-215, FEATURE-078 D7): the project's conventions, its vocabulary and its
    /// hard-to-reverse choices. <c>project-conventions.json</c> in the project folder is the record later checks read (the
    /// conventions checker, TASK-219); <c>conventions.md</c> is rendered from it for people. A later analysis is given the
    /// active records (<see cref="PromptSection"/>) and its answer is merged (<see cref="Merge"/>): a record keeps its id,
    /// new ones are added, and one is retired only with a reason, never deleted. A record whose quote is not in the
    /// specification is dropped, so nothing is recorded that the specification does not say. Only for projects with the
    /// lifecycle layer (TASK-211); a project reset keeps them.
    /// </summary>
    public static class ProjectConventions
    {
        public const string FileName = "project-conventions.json";
        public const string PageName = "conventions.md";
        public const string Active = "active";
        public const string Retired = "retired";

        private static readonly Dictionary<string, string> Prefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["convention"] = "CONV", ["term"] = "TERM", ["decision"] = "DEC"
        };

        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true
        };

        /// <summary>
        /// The records in <paramref name="folder"/>, or none when there are none yet. A file that does not parse throws
        /// <see cref="ProjectFileUnreadableException"/>: read as none, the next merge saved over it (TASK-343).
        /// </summary>
        public static async Task<ProjectConventionsDocument> LoadAsync(string folder)
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return new ProjectConventionsDocument();
            try
            {
                return JsonSerializer.Deserialize<ProjectConventionsDocument>(await File.ReadAllTextAsync(path), Json)
                    is { Entries: not null } document ? document : throw new ProjectFileUnreadableException(path);
            }
            catch (JsonException ex)
            {
                throw new ProjectFileUnreadableException(path, ex);
            }
        }

        /// <summary>
        /// Merges what Wyrm's <paramref name="recommendation"/> says about the records into those in <paramref name="folder"/>
        /// and saves them, then takes the records off the recommendation (they live in <see cref="FileName"/>, not in
        /// <c>wyrm-recommendation.json</c>). Nothing is written when the recommendation carries no records.
        /// </summary>
        public static async Task<ProjectConventionsDocument?> ApplyAsync(string folder, string specification,
            WyrmRecommendation recommendation, DateTime now)
        {
            if (recommendation.Records == null && recommendation.RetiredRecords == null)
                return null;
            var merged = Merge(await LoadAsync(folder), specification, recommendation.Records ?? new(),
                recommendation.RetiredRecords ?? new(), now);
            recommendation.Records = null;
            recommendation.RetiredRecords = null;
            await SaveAsync(folder, merged);
            return merged;
        }

        /// <summary>Saves the records and renders <c>conventions.md</c> beside them.</summary>
        public static async Task SaveAsync(string folder, ProjectConventionsDocument document)
        {
            Directory.CreateDirectory(folder);
            await AtomicText.WriteAsync(Path.Combine(folder, FileName), JsonSerializer.Serialize(document, Json));
            await AtomicText.WriteAsync(Path.Combine(folder, PageName), Render(document));
        }

        /// <summary>
        /// Merges an analysis's <paramref name="drafts"/> and <paramref name="retired"/> into <paramref name="document"/>,
        /// returning a new document. A draft with a known id updates that record (and brings a retired one back); one without
        /// a known id matching a record's kind and text updates it; any other is added with the kind's next id. A draft with
        /// an unknown kind, no text, or a quote not found in <paramref name="specification"/> is dropped. A retirement
        /// without a reason is ignored. A record the analysis leaves out stays as it was.
        /// </summary>
        public static ProjectConventionsDocument Merge(ProjectConventionsDocument document, string specification,
            IReadOnlyList<ProjectRecordDraft> drafts, IReadOnlyList<RetiredRecord> retired, DateTime now)
        {
            var entries = document.Entries.Select(Copy).ToList();
            var spec = Normalize(specification);

            foreach (var draft in drafts)
            {
                var kind = draft.Kind?.Trim().ToLowerInvariant() ?? "";
                var text = draft.Text?.Trim() ?? "";
                // A quoted list line comes without its bullet or number
                var source = Regex.Replace(draft.Source?.Trim() ?? "", @"^([-*+]|\d+[.)])\s+", "");
                if (!Prefixes.ContainsKey(kind) || text.Length == 0 || source.Length == 0 || !spec.Contains(Normalize(source)))
                    continue;

                var existing = entries.FirstOrDefault(e => string.Equals(e.Id, draft.Id?.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? entries.FirstOrDefault(e => e.Kind == kind && Normalize(e.Text) == Normalize(text));
                if (existing != null)
                {
                    existing.Text = text;
                    existing.Source = source;
                    existing.Status = Active;
                    existing.RetiredAt = null;
                    existing.RetiredReason = null;
                    continue;
                }

                var prefix = Prefixes[kind];
                var next = entries.Where(e => e.Id.StartsWith(prefix + "-", StringComparison.Ordinal))
                    .Select(e => int.TryParse(e.Id[(prefix.Length + 1)..], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
                entries.Add(new ConventionEntry { Id = $"{prefix}-{next}", Kind = kind, Text = text, Source = source, RecordedAt = now });
            }

            foreach (var retirement in retired)
            {
                var entry = entries.FirstOrDefault(e => string.Equals(e.Id, retirement.Id?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (entry == null || entry.Status == Retired || string.IsNullOrWhiteSpace(retirement.Reason))
                    continue;
                entry.Status = Retired;
                entry.RetiredAt = now;
                entry.RetiredReason = retirement.Reason.Trim();
            }

            return new ProjectConventionsDocument { Entries = entries };
        }

        /// <summary>
        /// The active records still in force (TASK-240): those whose quoted source is in <paramref name="specification"/>,
        /// matched as <see cref="Merge"/> matches a draft's quote. A record whose source the specification no longer holds
        /// is not enforced; Wyrm retires it at its next run.
        /// </summary>
        public static IReadOnlyList<ConventionEntry> InForce(ProjectConventionsDocument document, string specification)
        {
            var spec = Normalize(specification);
            return document.Entries
                .Where(e => e.Status == Active && !string.IsNullOrWhiteSpace(e.Source)
                            && spec.Contains(Normalize(Regex.Replace(e.Source.Trim(), @"^([-*+]|\d+[.)])\s+", ""))))
                .ToList();
        }

        /// <summary>
        /// What Wyrm is given to update the records: the active ones by id, and how to answer. An empty document asks for a
        /// first set.
        /// </summary>
        public static string PromptSection(ProjectConventionsDocument document)
        {
            var text = new StringBuilder();
            text.AppendLine("## PROJECT RECORDS (lasting, kept across analyses)");
            text.AppendLine();
            text.AppendLine("Record the project's conventions (rules its code must follow), its vocabulary (terms it defines) and its " +
                            "hard-to-reverse choices (with their constraints). Only what the specification says: each record quotes " +
                            "the specification line it comes from, word for word, as \"source\".");
            var active = document.Entries.Where(e => e.Status == Active).ToList();
            if (active.Count == 0)
            {
                text.AppendLine("There are none yet.");
            }
            else
            {
                text.AppendLine("The current records:");
                foreach (var e in active)
                    text.AppendLine($"- {e.Id}: {e.Text} ({e.Kind}; source: \"{e.Source}\")");
                text.AppendLine("Return every record that still holds with its id (reworded if needed), new ones without an id, " +
                                "and in RetiredRecords only one the specification now contradicts or dropped, with the reason. " +
                                "A record you leave out is kept as it is.");
            }
            return text.ToString();
        }

        /// <summary><c>conventions.md</c>: the active records by kind, each with its quote, then the retired ones and why.</summary>
        public static string Render(ProjectConventionsDocument document)
        {
            var text = new StringBuilder();
            text.AppendLine("# Project conventions");
            text.AppendLine();
            text.AppendLine($"_Recorded by Wyrm from the specification; rendered from `{FileName}`. Do not edit by hand._");
            foreach (var (kind, title) in new[] { ("convention", "Conventions"), ("term", "Vocabulary"), ("decision", "Hard-to-reverse choices") })
            {
                var entries = document.Entries.Where(e => e.Kind == kind && e.Status == Active).ToList();
                text.AppendLine();
                text.AppendLine($"## {title}");
                text.AppendLine();
                if (entries.Count == 0)
                    text.AppendLine("None recorded.");
                foreach (var e in entries)
                {
                    text.AppendLine($"- **{e.Id}** {e.Text}");
                    text.AppendLine($"  > {e.Source}");
                }
            }
            var retired = document.Entries.Where(e => e.Status == Retired).ToList();
            if (retired.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("## Retired");
                text.AppendLine();
                foreach (var e in retired)
                    text.AppendLine($"- ~~**{e.Id}** {e.Text}~~ — {e.RetiredReason} ({e.RetiredAt:yyyy-MM-dd})");
            }
            return text.ToString();
        }

        private static ConventionEntry Copy(ConventionEntry e) => new()
        {
            Id = e.Id, Kind = e.Kind, Text = e.Text, Source = e.Source, Status = e.Status,
            RecordedAt = e.RecordedAt, RetiredAt = e.RetiredAt, RetiredReason = e.RetiredReason
        };

        private static string Normalize(string text) =>
            Regex.Replace(text.Replace('“', '"').Replace('”', '"').Replace('’', '\'').ToLowerInvariant(), @"\s+", " ").Trim();
    }
}
