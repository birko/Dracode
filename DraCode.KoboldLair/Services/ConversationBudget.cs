using DraCode.KoboldLair.Models.Configuration;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// How much conversation a Kobold sends on one model call (TASK-327, CR-27): Birko's
    /// <c>AgentOptions.MaxConversationCharacters</c> (TASK-1105), set from the model's context window. A long run sent its
    /// whole conversation on every call until the provider refused it; over the budget, Birko sends a copy that keeps the
    /// first user message and a tail that never splits a tool call from its result, and the run keeps everything.
    /// </summary>
    public static class ConversationBudget
    {
        /// <summary>
        /// The provider configuration key carrying the model's context window in tokens: a provider's
        /// <c>Configuration</c> may set it for all its models, and <see cref="ProviderConfig.ContextWindows"/> (the stored
        /// models' context windows) sets it for one.
        /// </summary>
        public const string ContextWindowKey = "contextWindow";

        /// <summary>Characters counted per token: low, as code and JSON (what Birko measures) run 3–4.</summary>
        public const int CharactersPerToken = 3;

        /// <summary>
        /// The most tokens kept back from the window for what the budget does not measure: the system prompt, the tool
        /// definitions and the reply. A quarter of a smaller window.
        /// </summary>
        public const int MaxReservedTokens = 16_384;

        /// <summary>The context window a provider configuration names, or null when it names none (or not a positive number).</summary>
        public static int? ContextWindowOf(IReadOnlyDictionary<string, string>? config) =>
            config != null && config.TryGetValue(ContextWindowKey, out var text) && int.TryParse(text, out var tokens) && tokens > 0
                ? tokens
                : null;

        /// <summary>The characters a conversation may take for a model with this context window; 0 (no budget) for none.</summary>
        public static int CharactersFor(int contextWindowTokens)
        {
            if (contextWindowTokens <= 0)
                return 0;
            var reserved = Math.Min(contextWindowTokens / 4, MaxReservedTokens);
            return (int)Math.Min(int.MaxValue, (long)(contextWindowTokens - reserved) * CharactersPerToken);
        }

        /// <summary>
        /// The budget for a model run with <paramref name="config"/>: its own context window, else
        /// <see cref="AgentLimits.DefaultContextWindowTokens"/>.
        /// </summary>
        public static int CharactersFor(IReadOnlyDictionary<string, string>? config, AgentLimits limits) =>
            CharactersFor(ContextWindowOf(config) ?? limits.DefaultContextWindowTokens);
    }
}
