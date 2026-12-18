using Birko.AI.Models;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// The Kobold planner gave no plan: its model call failed (with the provider's classification in
    /// <see cref="Failure"/>), or it answered twice without calling the plan tool (TASK-284). The task fails with this
    /// message; a transient <see cref="Failure"/> is retried by failure recovery.
    /// </summary>
    public sealed class PlanningFailedException(string message, LlmFailure? failure = null) : Exception(message)
    {
        /// <summary>The provider's classification of a failed model call; null when the planner answered without a plan.</summary>
        public LlmFailure? Failure { get; } = failure;
    }
}
