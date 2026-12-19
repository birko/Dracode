using Birko.AI.Agents;
using Birko.AI.Factories;
using Birko.AI.Providers;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Validates and normalizes agent types to ensure only valid agent types are used.
    /// Prevents area names (like "frontend", "backend") from being used as agent types.
    /// Valid types are loaded from AgentFactory at startup.
    /// </summary>
    public static class AgentTypeValidator
    {
        /// <summary>
        /// Valid agent types loaded from AgentFactory.
        /// Area names (frontend, backend, etc.) are NOT valid agent types.
        /// </summary>
        public static readonly HashSet<string> ValidAgentTypes;

        /// <summary>
        /// Maps common invalid agent types (area names) to valid agent types.
        /// Used when LLM mistakenly uses area names as agent types.
        /// </summary>
        private static readonly Dictionary<string, string> AreaToAgentMapping = new(StringComparer.OrdinalIgnoreCase)
        {
            // Area names -> default agent types
            { "frontend", "javascript" },  // Default frontend to JS
            { "backend", "coding" },       // Default backend to general coding
            { "database", "coding" },      // Database tasks use general coding
            { "infrastructure", "coding" },// Infrastructure uses general coding
            { "testing", "coding" },       // Testing area (note: "test" agent type is valid)
            { "security", "coding" },      // Security uses general coding
            { "web", "javascript" },       // Web defaults to JS
            { "api", "coding" },           // API tasks use general coding
            { "ui", "css" },               // UI defaults to CSS
            { "general", "coding" },       // General fallback
        };

        static AgentTypeValidator()
        {
            // Ensure registrations are loaded (RegisterAll is idempotent and also registers providers).
            AgentRegistration.RegisterAll();

            // Load valid agent types from AgentFactory (includes primary types)
            ValidAgentTypes = new HashSet<string>(
                AgentFactory.GetRegisteredAgentTypes(),
                StringComparer.OrdinalIgnoreCase);

            // Also include aliases as valid inputs (they'll be normalized to primary types)
            foreach (var alias in AgentFactory.GetRegisteredAliases().Keys)
            {
                ValidAgentTypes.Add(alias);
            }
        }

        /// <summary>
        /// Validates and normalizes an agent type.
        /// Returns the valid agent type, or "coding" as fallback.
        /// </summary>
        /// <param name="agentType">The agent type to validate</param>
        /// <returns>A valid agent type string (normalized to lowercase)</returns>
        public static string Normalize(string? agentType)
        {
            if (string.IsNullOrWhiteSpace(agentType))
                return "coding";

            var lowerType = agentType.ToLowerInvariant();

            // Check if it's a registered agent type
            if (AgentFactory.IsRegistered(lowerType))
                return AgentFactory.ResolveAgentType(lowerType);

            // Try to map area names to valid agent types
            if (AreaToAgentMapping.TryGetValue(agentType, out var mapped))
                return mapped;

            // Fallback to coding
            return "coding";
        }

        /// <summary>
        /// Checks if an agent type is valid (includes aliases).
        /// </summary>
        /// <param name="agentType">The agent type to check</param>
        /// <returns>True if the agent type is valid or is a known alias</returns>
        public static bool IsValid(string? agentType)
        {
            if (string.IsNullOrWhiteSpace(agentType))
                return false;

            return ValidAgentTypes.Contains(agentType);
        }

        /// <summary>
        /// Gets a comma-separated list of valid agent types for error messages.
        /// </summary>
        public static string GetValidTypesString()
        {
            return string.Join(", ", AgentFactory.GetRegisteredAgentTypes().Order());
        }

        // How the prompts group the types (TASK-304). Only the grouping lives here: which types exist is the registry's.
        private static readonly (string Group, string[] Types)[] PromptGrouping =
        [
            ("Systems", ["csharp", "cpp", "assembler", "php", "python"]),
            ("Web", ["javascript", "typescript", "html", "css", "react", "angular"]),
            ("Media", ["svg", "bitmap", "image", "media"]),
            ("Quality", ["debug", "test", "refactor", "documentation"]),
            ("Other", ["diagramming", "coding"]),
        ];

        private static readonly Dictionary<string, string> PromptNotes = new() { ["coding"] = "general fallback" };

        /// <summary>
        /// The registered agent types in the prompts' groups, in order (TASK-304: four prompts typed the list by hand and
        /// had drifted apart). A grouped type the registry lacks is left out, a registered type no group names goes to
        /// Other, and a group left empty is dropped.
        /// </summary>
        public static IReadOnlyList<(string Group, IReadOnlyList<string> Types)> PromptGroups => LazyPromptGroups.Value;

        // Built on first use: a field initializer runs before the static constructor registers the agents, and would
        // read an empty registry.
        private static readonly Lazy<List<(string Group, IReadOnlyList<string> Types)>> LazyPromptGroups = new(BuildPromptGroups);

        private static List<(string Group, IReadOnlyList<string> Types)> BuildPromptGroups()
        {
            AgentRegistration.RegisterAll();
            var registered = AgentFactory.GetRegisteredAgentTypes().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var grouped = PromptGrouping.SelectMany(g => g.Types).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ungrouped = registered.Where(t => !grouped.Contains(t)).Order().ToList();
            return PromptGrouping
                .Select(g => (g.Group, Types: (IReadOnlyList<string>)g.Types.Where(registered.Contains)
                    .Concat(g.Group == "Other" ? ungrouped : []).ToList()))
                .Where(g => g.Types.Count > 0)
                .ToList();
        }

        /// <summary>The valid agent types as the prompts list them, one <c>- **Group**: a, b</c> line per group.</summary>
        public static string PromptList() => string.Join("\n", PromptGroups.Select(g =>
            $"- **{g.Group}**: " + string.Join(", ", g.Types.Select(t => PromptNotes.TryGetValue(t, out var note) ? $"{t} ({note})" : t))));
    }
}
