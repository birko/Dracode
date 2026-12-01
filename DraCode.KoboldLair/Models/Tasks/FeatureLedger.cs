using System.Text.Json.Serialization;

namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>A decision's state in a feature's ledger (TASK-214, FEATURE-078 D6).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FeatureDecisionState
    {
        /// <summary>Raised by the interview, waiting on the person; never built.</summary>
        Proposed,
        /// <summary>Build it.</summary>
        Approved,
        /// <summary>Not now; never built until decided again.</summary>
        Deferred,
        /// <summary>Approved in an altered form, which is the decision's current text; built.</summary>
        Changed,
        /// <summary>Rejected or out of scope; never built, never deleted.</summary>
        Removed
    }

    /// <summary>One decision in a feature's ledger: its current form, its state and why, and every change to it.</summary>
    public class FeatureDecision
    {
        /// <summary><c>D1</c>, <c>D2</c>, … within the feature.</summary>
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public FeatureDecisionState State { get; set; } = FeatureDecisionState.Proposed;
        /// <summary>Why it is in its state, in the person's words.</summary>
        public string? Reason { get; set; }
        /// <summary>Dragon's recommendation when it was proposed, with its reason.</summary>
        public string? Recommendation { get; set; }
        public DateTime RecordedAt { get; set; }
        /// <summary>Every state change, oldest first (append-only).</summary>
        public List<FeatureDecisionChange> History { get; set; } = new();
    }

    /// <summary>One change of a decision's state, and its text when <c>changed</c> altered it.</summary>
    public class FeatureDecisionChange
    {
        public DateTime At { get; set; }
        public FeatureDecisionState From { get; set; }
        public FeatureDecisionState To { get; set; }
        public string Reason { get; set; } = "";
        public string? FormerText { get; set; }
    }

    /// <summary>
    /// A feature's decision ledger (TASK-214, FEATURE-078 D6): the interview's choices recorded as proposed decisions with
    /// Dragon's recommendation, each then approved, deferred, changed or removed by the person with a reason. Only
    /// approved and changed decisions are built; a feature with no decisions is built whole, as before.
    /// </summary>
    public static class FeatureLedger
    {
        /// <summary>Records a proposed decision on <paramref name="feature"/> and returns it.</summary>
        public static FeatureDecision Add(Feature feature, string text, string? recommendation, DateTime now)
        {
            var next = feature.Decisions.Select(d => int.TryParse(d.Id.TrimStart('D', 'd'), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            var decision = new FeatureDecision
            {
                Id = $"D{next}", Text = text.Trim(), Recommendation = string.IsNullOrWhiteSpace(recommendation) ? null : recommendation.Trim(),
                RecordedAt = now
            };
            feature.Decisions.Add(decision);
            return decision;
        }

        /// <summary>
        /// Moves a decision to <paramref name="state"/> (approved, deferred, changed or removed) with the person's
        /// <paramref name="reason"/>; <c>changed</c> may give the decision's <paramref name="newText"/>. Returns null when
        /// done, else why it was refused.
        /// </summary>
        public static string? Decide(Feature feature, string decisionId, string state, string? reason, DateTime now, string? newText = null)
        {
            var decision = feature.Decisions.FirstOrDefault(d => string.Equals(d.Id, decisionId?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (decision == null)
                return $"No decision {decisionId} in feature '{feature.Name}'.";
            if (!Enum.TryParse<FeatureDecisionState>(state?.Trim(), ignoreCase: true, out var to) || to == FeatureDecisionState.Proposed
                || !Enum.IsDefined(to) || int.TryParse(state, out _))
                return "A decision is approved, deferred, changed or removed.";
            if (string.IsNullOrWhiteSpace(reason))
                return "A decision needs the person's reason.";

            var change = new FeatureDecisionChange { At = now, From = decision.State, To = to, Reason = reason.Trim() };
            if (to == FeatureDecisionState.Changed && !string.IsNullOrWhiteSpace(newText) && newText.Trim() != decision.Text)
            {
                change.FormerText = decision.Text;
                decision.Text = newText.Trim();
            }
            decision.State = to;
            decision.Reason = reason.Trim();
            decision.History.Add(change);
            return null;
        }

        /// <summary>
        /// The features' ledgers as a source the question chain's levels answer from (TASK-239, FEATURE-078 D18, D19): each
        /// decision with its state, its current form and the person's reason, and what the state means for building, so a
        /// proposed, deferred or removed decision is never read as settled. Null when no feature keeps a ledger.
        /// </summary>
        public static string? SourceText(IEnumerable<Feature> features)
        {
            var kept = features.Where(f => f.Decisions.Count > 0).ToList();
            if (kept.Count == 0)
                return null;
            var text = new System.Text.StringBuilder("### Feature decisions\n");
            foreach (var feature in kept)
            {
                text.Append($"#### {feature.Name}\n");
                foreach (var d in feature.Decisions)
                {
                    var meaning = d.State switch
                    {
                        FeatureDecisionState.Approved or FeatureDecisionState.Changed => "decided: build it",
                        FeatureDecisionState.Deferred => "not to be built now",
                        FeatureDecisionState.Removed => "not to be built",
                        _ => "not decided yet, so it settles nothing"
                    };
                    var why = d.Reason is { } r ? $" (the person: {r})" : "";
                    text.Append($"- {d.Id} {d.State.ToString().ToLowerInvariant()}: {d.Text} — {meaning}{why}\n");
                }
            }
            return text.ToString();
        }

        /// <summary>What of the feature is built: its approved and changed decisions, or null when it has no ledger (built whole).</summary>
        public static IReadOnlyList<FeatureDecision>? Buildable(Feature feature) =>
            feature.Decisions.Count == 0
                ? null
                : feature.Decisions.Where(d => d.State is FeatureDecisionState.Approved or FeatureDecisionState.Changed).ToList();
    }
}
