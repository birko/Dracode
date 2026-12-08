using System.Text.RegularExpressions;
using Birko.AI.Orchestration.Models;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// What a reflection's <c>blockers</c> really say (TASK-261). Models often fill the optional field with "None",
    /// "n/a" or "None — carrying on" when nothing blocks them; that is no blocker, and must neither count as a repeated
    /// one nor be shown as a reason. A blocker that only starts with such a word ("None of the tests pass") is real.
    /// </summary>
    public static partial class ReflectionBlockers
    {
        [GeneratedRegex(@"^\s*(none|n/?a|nothing|no\s+blockers?(\s+(so\s+far|yet))?|-+)\s*($|[.,;:!(—–-])",
            RegexOptions.IgnoreCase)]
        private static partial Regex NoBlocker();

        /// <summary>The blocker, trimmed; null when there is none or the text only says there is none.</summary>
        public static string? Meaningful(string? blockers)
        {
            if (string.IsNullOrWhiteSpace(blockers) || NoBlocker().IsMatch(blockers))
                return null;
            return blockers.Trim();
        }

        /// <summary>The latest real blocker of <paramref name="reflections"/>, or null.</summary>
        public static string? Latest(IEnumerable<ReflectionEntry> reflections) =>
            reflections.Select(r => Meaningful(r.Blockers)).LastOrDefault(b => b != null);

        /// <summary>
        /// The blocker when each of the last <paramref name="count"/> reflections reports the same real one (case
        /// ignored); null otherwise.
        /// </summary>
        public static string? Repeated(IReadOnlyList<ReflectionEntry> reflections, int count)
        {
            if (count <= 0 || reflections.Count < count)
                return null;
            // A reflection with no real blocker breaks the run: null is one more distinct value, and all null is no blocker
            var recent = reflections.Skip(reflections.Count - count).Select(r => Meaningful(r.Blockers)).ToList();
            return recent.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? recent[0] : null;
        }
    }
}
