using System.Text.Json;
using DraCode.KoboldLair.Models.Agents;

namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>
    /// A change the automatic route proposed for an escalation, held for a person's approval (TASK-255, FEATURE-029):
    /// a plan revision (the revised plan) or a task refinement (Wyvern's proposal). Stored as JSON on its decision
    /// (<see cref="PendingDecision.ProposalJson"/>, <see cref="PendingDecisionSource.Proposal"/>).
    /// </summary>
    public sealed class ChangeProposal
    {
        public const string PlanRevision = "plan_revision";
        public const string TaskRefinement = "task_refinement";

        /// <summary>The card's answers: apply the change, reject it, or have another one proposed.</summary>
        public const string Apply = "Apply";
        public const string Reject = "Reject";
        public const string AskAgain = "Ask for another proposal";

        public static readonly string[] Options = [Apply, Reject, AskAgain];

        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        public string Kind { get; set; } = PlanRevision;

        /// <summary>What would change, as the card shows it.</summary>
        public string Description { get; set; } = "";

        /// <summary>Why the planner or Wyvern proposed it.</summary>
        public string Reason { get; set; } = "";

        /// <summary>A plan revision: the plan as revised.</summary>
        public KoboldImplementationPlan? RevisedPlan { get; set; }

        /// <summary>A task refinement: Wyvern's proposal.</summary>
        public WyvernRefinementResult? Refinement { get; set; }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        /// <summary>The proposal a decision holds; null for any other decision or one that does not read.</summary>
        public static ChangeProposal? Of(PendingDecision decision)
        {
            if (decision.Source != PendingDecisionSource.Proposal || string.IsNullOrWhiteSpace(decision.ProposalJson))
                return null;
            try
            {
                return JsonSerializer.Deserialize<ChangeProposal>(decision.ProposalJson, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// What an answer asks for and the words after it: "Apply", "Reject: keep the REST client" or "Ask for another
        /// proposal: use the proxy". Free text naming none of them asks for another proposal with those words.
        /// </summary>
        public static (string Verb, string Words) Read(string? answer)
        {
            var text = (answer ?? "").Trim();
            foreach (var verb in Options)
            {
                if (!text.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
                    continue;
                var rest = text[verb.Length..];
                if (rest.Length > 0 && char.IsLetterOrDigit(rest[0]))
                    continue; // "Applying …" is not "Apply"
                return (verb, rest.TrimStart(' ', ':', '-', '—', ',', '.').Trim());
            }
            return (AskAgain, text);
        }
    }
}

namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>Which changes answering an escalation wait for a person's approval, per project (TASK-255).</summary>
    public interface IProposalApprovalPolicy
    {
        ProposalApproval ApprovalFor(string projectId);
    }

    /// <param name="PlanRevisions">A plan revision waits for approval.</param>
    /// <param name="TaskRefinements">A task refinement waits for approval.</param>
    /// <param name="Timeout">How long a proposal waits before it is applied; null waits until answered.</param>
    public sealed record ProposalApproval(bool PlanRevisions = false, bool TaskRefinements = false, TimeSpan? Timeout = null);
}
