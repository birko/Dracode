using Birko.AI.Models;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// Whether a task's specification changed since the task was assigned (TASK-335, CR-43): the version recorded in
    /// <c>specification.features.json</c> or the file's content hash differs. Holds what the task was assigned (the
    /// path, the version, the hash, and the specification's own text inside the context Drake built), replaces only that
    /// text in the context when it changed (TASK-297), and says what a run resumed from an older conversation is told
    /// (TASK-320). Moved out of <see cref="Kobold"/>, whose run paths ask it before their first model call.
    /// </summary>
    internal sealed class SpecificationWatch
    {
        private readonly string? _path;
        private readonly ILogger? _logger;
        private int _version;
        private string? _hash;

        internal SpecificationWatch(string? path = null, int version = 1, string? text = null, ILogger? logger = null)
        {
            _path = path;
            _version = version;
            Text = text;
            _hash = text == null ? null : Projects.Specification.ComputeHash(text);
            _logger = logger;
        }

        /// <summary>The specification's own text inside the task's context, as the task last read it.</summary>
        internal string? Text { get; private set; }

        /// <summary>
        /// Reads the specification file and, when its version or content changed, returns <paramref name="context"/> with
        /// only the specification's text replaced: the constraints and everything else Drake put around it stay. A text
        /// not found in the context is added at its end under its own heading. Null when nothing changed, when there is no
        /// file, and the first time when nothing was recorded at assignment (the file as it is then is the baseline).
        /// </summary>
        internal async Task<string?> CheckAsync(string? context, string koboldId = "")
        {
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
                return null;

            try
            {
                var currentContent = await File.ReadAllTextAsync(_path);
                var currentHash = Projects.Specification.ComputeHash(currentContent);
                var persistedVersion = await PersistedVersionAsync(_path) ?? _version;

                // Nothing recorded at assignment to compare with: the file as it is now is the baseline
                if (_hash == null)
                {
                    _hash = currentHash;
                    _version = persistedVersion;
                    return null;
                }

                // Detect changes by version number OR content hash (handles downgrades and edits without version bump)
                var contentChanged = !string.Equals(currentHash, _hash, StringComparison.OrdinalIgnoreCase);
                var versionChanged = persistedVersion != _version;
                if (!versionChanged && !contentChanged)
                    return null;

                _logger?.LogWarning(
                    "Kobold {KoboldId}: Specification changed (version: {OldVersion} → {NewVersion}, content hash changed: {HashChanged}). Reloading context.",
                    koboldId, _version, persistedVersion, contentChanged);

                // Only the specification's own text is replaced (TASK-297)
                var current = context ?? "";
                var at = string.IsNullOrEmpty(Text) ? -1 : current.IndexOf(Text, StringComparison.Ordinal);
                var updated = at >= 0
                    ? current[..at] + currentContent + current[(at + Text!.Length)..]
                    : current + "\n\n## Project Specification (changed since this task was assigned)\n\n" + currentContent;
                Text = currentContent;
                _version = persistedVersion;
                _hash = currentHash;
                return updated;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Kobold {KoboldId}: Failed to check specification version", koboldId);
                return null;
            }
        }

        /// <summary>The version <c>specification.features.json</c> beside the specification records, if it records one.</summary>
        private static async Task<int?> PersistedVersionAsync(string specificationPath)
        {
            var featuresPath = Path.Combine(Path.GetDirectoryName(specificationPath) ?? "", "specification.features.json");
            if (!File.Exists(featuresPath))
                return null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(featuresPath));
                return doc.RootElement.TryGetProperty("specificationVersion", out var versionProp) ? versionProp.GetInt32() : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// What a run resumed from its conversation is told when the specification changed since that conversation was
        /// saved (TASK-320): the restored conversation carries the text it was first given, and a resume used to say
        /// nothing, so the task carried on against the old one. The run's own check finds no change, as it is assigned the
        /// current text. The specification changed when no user message of the conversation holds the text this run was
        /// given (or, for a first prompt over its budget, its fingerprint, TASK-296); a later resume that was told already
        /// holds it. Null then, and when that text is not inside <paramref name="context"/> as it is (nothing to compare).
        /// <paramref name="specification"/> is the specification as this run's prompt carries it.
        /// </summary>
        internal string? ChangeNote(string? context, IReadOnlyList<Message> restored, Func<string> specification, string koboldId = "")
        {
            var text = Text;
            if (string.IsNullOrWhiteSpace(text) || context?.Contains(text, StringComparison.Ordinal) != true)
                return null;
            var marker = FirstPromptBudget.Marker(text);
            if (restored.Any(m => m.Role == "user" && m.GetText() is var said &&
                                  (said.Contains(text, StringComparison.Ordinal) || said.Contains(marker, StringComparison.Ordinal))))
                return null;

            _logger?.LogInformation("Kobold {KoboldId}: the specification changed while the task was stopped; resuming with the current one",
                koboldId);
            return "# The project specification changed while this task was stopped\n\n" +
                   "What you read earlier in this conversation is an older version. Work from this one from now on: where " +
                   "they differ, this one wins.\n\n" + specification();
        }
    }
}
