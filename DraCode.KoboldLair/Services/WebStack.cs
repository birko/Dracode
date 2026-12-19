using DraCode.KoboldLair.Models.Agents;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Whether a project or a task is a web one (TASK-305), and the file rules only such a project is given. Wyvern, the
    /// Kobold planner and the Kobold gave every project these rules; a C# or Python project got "JavaScript → js/" and
    /// Wyvern's example layout (<c>js/</c>, <c>css/</c>), which an analysis could copy into its structure.
    /// </summary>
    public static class WebStack
    {
        /// <summary>The agent types that work on a web project.</summary>
        internal static readonly IReadOnlySet<string> AgentTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "javascript", "typescript", "react", "angular", "html", "css" };

        /// <summary>The words that make a language or stack entry a web one.</summary>
        private static readonly HashSet<string> Words =
            new(StringComparer.OrdinalIgnoreCase) { "javascript", "typescript", "html", "html5", "css", "css3", "react", "angular", "vue", "svelte" };

        /// <summary>The file rules of a web project, one per line, for every prompt that gives them.</summary>
        public static readonly IReadOnlyList<string> FileRules =
        [
            "`index.html` → root folder (ONLY the main HTML entry point goes in root)",
            "JavaScript/TypeScript files → `js/` or `src/` folder (e.g., `js/app.js`) - NEVER in root",
            "CSS/Stylesheets → `css/` folder (e.g., `css/styles.css`) - NEVER in root",
            "Images/Assets → `assets/` or `assets/images/` folder",
            "Components → `components/` folder for reusable UI pieces",
            "`.js`, `.ts` and `.css` files never go in the root: only config files (package.json, tsconfig.json) and the HTML entry point do",
        ];

        /// <summary>A task's agent type is a web one.</summary>
        public static bool IsWebAgentType(string? agentType) =>
            !string.IsNullOrWhiteSpace(agentType) && AgentTypes.Contains(agentType.Trim());

        /// <summary>Wyrm's recommendation names a web language, stack or agent type; no recommendation names none.</summary>
        public static bool Names(WyrmRecommendation? recommendation) =>
            recommendation != null
            && (recommendation.RecommendedLanguages.Concat(recommendation.TechnicalStack).Any(NamesWeb)
                || recommendation.RecommendedAgentTypes.Values.Any(IsWebAgentType));

        private static bool NamesWeb(string entry) =>
            entry.Split([' ', ',', '.', '/', '(', ')', '+', '-', ':', ';'], StringSplitOptions.RemoveEmptyEntries).Any(Words.Contains);
    }
}
