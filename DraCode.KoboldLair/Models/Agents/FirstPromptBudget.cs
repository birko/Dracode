using System.Security.Cryptography;
using System.Text;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// What a Kobold's first prompt may hold (TASK-296, CR-27): the specification and the workspace file list went in
    /// whole, so a large specification or a workspace full of generated files overflowed the model's context, the
    /// provider answered 400 and the task failed before its first step. What does not fit is cut and named in the prompt.
    /// </summary>
    internal static class FirstPromptBudget
    {
        /// <summary>Characters of the specification context a first prompt carries.</summary>
        internal static int SpecificationCharacters { get; set; } = 40_000;

        /// <summary>Workspace files a first prompt lists by name.</summary>
        internal static int WorkspaceFiles { get; set; } = 300;

        /// <summary>Folders never listed, at any depth: Birko's default (<c>.git</c>, <c>node_modules</c>, <c>bin</c>, <c>obj</c>) and <c>.vs</c>.</summary>
        internal static readonly IReadOnlyList<string> IgnoredDirectories =
            [.. Birko.AI.AgentOptions.DefaultIgnoredDirectories, ".vs", ".worktrees"];

        /// <summary>
        /// The specification context as a first prompt carries it: whole when it fits. Else the specification's own text
        /// is cut at a line end, keeping what Drake put around it (Wyrm's guidance and the constraints before it, the
        /// analysis, the project structure and the external-location note after it), with a closing line naming the
        /// sections left out and the fingerprint of the specification text (<see cref="Marker"/>). With no specification
        /// text to find in it, or too little room left around it, the context itself is cut the same way.
        /// </summary>
        internal static string Specification(string context, string? specificationText)
        {
            if (context.Length <= SpecificationCharacters) return context;

            var at = string.IsNullOrEmpty(specificationText) ? -1 : context.IndexOf(specificationText, StringComparison.Ordinal);
            var room = at < 0 ? 0 : SpecificationCharacters - (context.Length - specificationText!.Length);
            if (at >= 0 && room >= SpecificationCharacters / 4)
                return context[..at] + Cut(specificationText!, room, specificationText) + "\n" + context[(at + specificationText!.Length)..];
            return Cut(context, SpecificationCharacters, specificationText);
        }

        private static string Cut(string text, int budget, string? specificationText)
        {
            if (text.Length <= budget) return text;
            var cut = text.LastIndexOf('\n', budget);
            if (cut < budget / 2) cut = budget;
            var sections = text[cut..].Split('\n').Select(l => l.TrimEnd('\r'))
                .Where(l => l.StartsWith('#')).Select(l => l.TrimStart('#').Trim()).Where(l => l.Length > 0).ToList();

            var sb = new StringBuilder(text[..cut].TrimEnd());
            sb.AppendLine().AppendLine();
            sb.Append($"⚠ The project specification was cut to fit this prompt: {cut:N0} of {text.Length:N0} characters shown.");
            if (sections.Count > 0)
                sb.Append(" Not shown: " + string.Join("; ", sections.Take(20).Select(s => $"\"{s}\"")) +
                          (sections.Count > 20 ? $" and {sections.Count - 20} more sections" : "") + ".");
            else
                sb.Append(" The rest of its last section is not shown.");
            if (!string.IsNullOrEmpty(specificationText))
                sb.Append(' ').Append(Marker(specificationText));
            sb.AppendLine();
            return sb.ToString();
        }

        /// <summary>
        /// Names a specification text by its fingerprint, so a conversation that was given it cut can still be told apart
        /// from one given another version (TASK-320's resume check looks for the whole text, which a cut copy lacks).
        /// </summary>
        internal static string Marker(string specificationText) =>
            "[specification " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(specificationText)))[..16].ToLowerInvariant() + "]";

        /// <summary>The workspace's files, relative and with <c>/</c>, never entering an ignored folder at any depth.</summary>
        internal static List<string> ListWorkspace(string root)
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        if (!IgnoredDirectories.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                            pending.Push(sub);
                    files.AddRange(Directory.EnumerateFiles(dir).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                {
                    // A folder that cannot be read is left out of the list, as git status would
                }
            }
            files.Sort(StringComparer.Ordinal);
            return files;
        }

        /// <summary>The line a list cut at <see cref="WorkspaceFiles"/> ends with.</summary>
        internal static string MoreFiles(int notListed) =>
            $"…and {notListed} more files not listed here to fit this prompt; use list_files to see them.";
    }
}
