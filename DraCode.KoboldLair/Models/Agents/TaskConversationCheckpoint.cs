using System.Text.Json;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>
    /// A Kobold's saved conversation for its task (TASK-133): where in the plan it was, and the conversation in Birko's
    /// checkpoint format (<c>Birko.AI.Models.ConversationCheckpoint</c>, Birko TASK-535), which round-trips text, tool calls
    /// and tool results. Saved after each step and when a run stops, so a resumed run continues with its reasoning.
    /// </summary>
    public class TaskConversationCheckpoint
    {
        public string TaskId { get; set; } = string.Empty;
        public string ProjectId { get; set; } = string.Empty;

        /// <summary>Plan step index at the time of the save.</summary>
        public int StepIndex { get; set; }

        /// <summary>
        /// The steps of the parallel batch whose run saved it (0-based); null for a run of the whole plan. Only a run
        /// working the same steps resumes from it (TASK-171, FEATURE-028 D10).
        /// </summary>
        public List<int>? BatchSteps { get; set; }

        public DateTime SavedAt { get; set; } = DateTime.UtcNow;

        /// <summary>The conversation, as <c>ConversationCheckpoint.Serialize</c> writes it.</summary>
        public string? Conversation { get; set; }

        /// <summary>How many messages <see cref="Conversation"/> holds.</summary>
        public int MessageCount { get; set; }

        /// <summary>
        /// A file saved before TASK-133: each message's content serialized as it was. Read only, converted on restore;
        /// remove once no such file can be waiting (a task paused before the upgrade).
        /// </summary>
        public List<LegacyCheckpointMessage>? Messages { get; set; }
    }

    /// <summary>A message as the code before TASK-133 saved it. Read only.</summary>
    public class LegacyCheckpointMessage
    {
        public string? Role { get; set; }
        public JsonElement? Content { get; set; }
    }
}
