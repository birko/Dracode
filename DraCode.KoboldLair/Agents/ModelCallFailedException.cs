using Birko.AI.Models;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// An agent's model call failed or its provider is not configured (TASK-319): no reply came, so there was nothing to
    /// judge. <see cref="Failure"/> is the provider's classification (a rate limit, an outage). A caller that bounds
    /// unusable replies does not count this as one.
    /// </summary>
    public sealed class ModelCallFailedException(string message, LlmFailure failure) : Exception(message)
    {
        /// <summary>The provider's classification of the failed call.</summary>
        public LlmFailure Failure { get; } = failure;
    }
}
