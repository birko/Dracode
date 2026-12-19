namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// Wyvern's analysis (or its repair) was cut at the model's output limit (TASK-309): the reply stopped with
    /// <c>max_tokens</c>, so its JSON is unfinished, not malformed. It is never sent for repair, which would ask the same
    /// model to write the same oversized content again. An <see cref="InvalidOperationException"/>, which the analysis
    /// rethrows without a repair, as it does an empty reply.
    /// </summary>
    public sealed class AnalysisCutException(int charactersReceived)
        : InvalidOperationException(
            $"The analysis reply was cut at the model's output limit after {charactersReceived} characters: its JSON is "
            + "unfinished. A model with a larger output limit (max_tokens) is needed for a project this size.")
    {
        /// <summary>How much of the reply arrived before the cut.</summary>
        public int CharactersReceived { get; } = charactersReceived;
    }
}
