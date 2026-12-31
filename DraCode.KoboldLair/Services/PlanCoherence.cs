using System.Text.Json;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;

namespace DraCode.KoboldLair.Services
{
    /// <summary>One later step the coherence check found no longer holds, and the step to put in its place (TASK-028).</summary>
    /// <param name="Assumption">What the step assumed that the changed step contradicts.</param>
    public sealed record StepRevision(int Step, string Assumption, string Title, string Description,
        IReadOnlyList<string> FilesToCreate, IReadOnlyList<string> FilesToModify);

    /// <summary>The coherence check's answer: the later steps that no longer hold, none when all still do (TASK-028).</summary>
    public sealed record CoherenceVerdict(IReadOnlyList<StepRevision> Affected)
    {
        public static readonly CoherenceVerdict Holds = new(Array.Empty<StepRevision>());

        /// <summary>
        /// Reads <c>{ "affected": [ { "step", "assumption", "title", "description", "filesToCreate", "filesToModify" } ] }</c>;
        /// null when the reply holds no such object. An entry without a step number, an assumption or a description is
        /// left out: a revision nobody can explain is not applied.
        /// </summary>
        public static CoherenceVerdict? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("affected", out var list) || list.ValueKind != JsonValueKind.Array)
                    return null;
                var affected = new List<StepRevision>();
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("step", out var step) || !step.TryGetInt32(out var index)
                        || Text(item, "assumption") is not { } assumption || Text(item, "description") is not { } description)
                        continue;
                    affected.Add(new StepRevision(index, assumption, Text(item, "title") ?? "", description,
                        Files(item, "filesToCreate"), Files(item, "filesToModify")));
                }
                return new CoherenceVerdict(affected);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonElement item, string name) =>
            item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()!.Trim()
                : null;

        private static IReadOnlyList<string> Files(JsonElement item, string name) =>
            item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!.Trim())
                    .Where(f => f.Length > 0).ToList()
                : Array.Empty<string>();
    }

    public enum CoherenceOutcomeKind { Holds, Revised, Escalate }

    /// <summary>What applying a verdict did: nothing, revised these steps, or the plan needs more than a few revised steps.</summary>
    /// <param name="Note">For the Kobold (Revised) or the escalation's summary (Escalate).</param>
    public sealed record CoherenceOutcome(CoherenceOutcomeKind Kind, IReadOnlyList<int> Revised, string Note)
    {
        public static readonly CoherenceOutcome Holds = new(CoherenceOutcomeKind.Holds, Array.Empty<int>(), "");
    }

    /// <summary>Asks whether a plan's later steps still hold after one step changed (TASK-028).</summary>
    public interface IPlanCoherenceCheck
    {
        /// <summary>The verdict on <paramref name="later"/>, or null when the check gave no usable answer.</summary>
        Task<CoherenceVerdict?> CheckAsync(KoboldImplementationPlan plan, ImplementationStep changed, StepStatus status,
            IReadOnlyList<ImplementationStep> later, string workingDirectory, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The cross-step coherence check (TASK-028, FEATURE-034): when a step fails for good, is skipped, or completes with
    /// output a later step uses, the later steps' assumptions are checked; contradicted ones are revised in place, and a
    /// revision too large for that goes to the escalation route (WrongApproach), which revises the whole remaining plan.
    /// </summary>
    public static class PlanCoherence
    {
        /// <summary>How <c>update_plan_step</c> marks a step skipped because a step it depends on failed.</summary>
        public const string BlockedPrefix = "Blocked: dependency on failed step";

        /// <summary>How the check's escalation starts.</summary>
        public const string EscalationPrefix = "Plan coherence: ";

        /// <summary>The later steps a check may revise: pending ones, and those skipped only because a step failed.</summary>
        public static IReadOnlyList<ImplementationStep> Revisable(ImplementationPlan plan, ImplementationStep changed) =>
            plan.Steps.Where(s => s.Index > changed.Index
                                  && (s.Status == StepStatus.Pending
                                      || s.Status == StepStatus.Skipped && s.Output?.StartsWith(BlockedPrefix, StringComparison.Ordinal) == true))
                .ToList();

        /// <summary>
        /// The steps to check after <paramref name="changed"/> became <paramref name="status"/>, none when no check is due:
        /// a step that failed for good or was skipped puts every later step in question; a completed one only when a later
        /// step uses what it wrote. A healthy step that nothing later depends on costs nothing.
        /// </summary>
        public static IReadOnlyList<ImplementationStep> ToCheck(ImplementationPlan plan, ImplementationStep changed, StepStatus status)
        {
            var later = Revisable(plan, changed);
            return status switch
            {
                StepStatus.Failed or StepStatus.Skipped => later,
                StepStatus.Completed when later.Any(s => Consumes(changed, s)) => later,
                _ => Array.Empty<ImplementationStep>()
            };
        }

        /// <summary>
        /// Whether <paramref name="consumer"/> uses a file <paramref name="producer"/> writes: it edits or creates it, or
        /// names it in its description or expected content.
        /// </summary>
        public static bool Consumes(ImplementationStep producer, ImplementationStep consumer)
        {
            var written = producer.FilesToCreate.Concat(producer.FilesToModify).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            if (written.Count == 0)
                return false;
            var touched = consumer.FilesToCreate.Concat(consumer.FilesToModify).ToList();
            var text = consumer.Description + "\n" + string.Join("\n", consumer.ExpectedContent);
            return written.Any(f => touched.Contains(f, StringComparer.OrdinalIgnoreCase)
                                    || text.Contains(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Applies <paramref name="verdict"/> to the steps that were offered (<paramref name="checkedSteps"/>; any other step
        /// it names is ignored). A step the check revised before is never revised by it again, so a second contradiction
        /// escalates rather than oscillate; more than half of the offered steps (and more than one) escalates too. Otherwise
        /// each affected step is replaced in place, pending again, and recorded as revised.
        /// </summary>
        public static CoherenceOutcome Apply(KoboldImplementationPlan plan, ImplementationStep changed,
            IReadOnlyList<ImplementationStep> checkedSteps, CoherenceVerdict verdict)
        {
            var offered = checkedSteps.Select(s => s.Index).ToHashSet();
            var affected = verdict.Affected.Where(r => offered.Contains(r.Step)).GroupBy(r => r.Step).Select(g => g.First())
                .OrderBy(r => r.Step).ToList();
            if (affected.Count == 0)
                return CoherenceOutcome.Holds;

            var again = affected.Where(r => plan.CoherenceRevisedSteps.Contains(r.Step)).ToList();
            if (again.Count > 0)
                return Escalate($"step {changed.Index} contradicts step(s) {Numbers(again)} again, which the check already revised once: {again[0].Assumption}");
            if (affected.Count > 1 && affected.Count * 2 > checkedSteps.Count)
                return Escalate($"{affected.Count} of the {checkedSteps.Count} remaining steps no longer hold after step {changed.Index}: {affected[0].Assumption}");

            foreach (var r in affected)
            {
                var step = plan.Steps.First(s => s.Index == r.Step);
                if (r.Title.Length > 0)
                    step.Title = r.Title;
                step.Description = r.Description;
                step.FilesToCreate = r.FilesToCreate.ToList();
                step.FilesToModify = r.FilesToModify.ToList();
                step.ExpectedContent.Clear(); // what the step expected before it was rewritten (TASK-389)
                step.Status = StepStatus.Pending;
                step.Output = null;
                step.ErrorMessage = null;
                plan.CoherenceRevisedSteps.Add(r.Step);
                plan.AddLogEntry($"Step {r.Step} revised by the coherence check after step {changed.Index}: {r.Assumption}");
            }
            var lines = affected.Select(r => $"  - Step {r.Step}: {(r.Title.Length > 0 ? r.Title : "revised")} (it assumed: {r.Assumption})");
            return new CoherenceOutcome(CoherenceOutcomeKind.Revised, affected.Select(r => r.Step).ToList(),
                $"🔁 The coherence check revised {affected.Count} later step(s) after step {changed.Index}; read them again before you reach them:\n{string.Join("\n", lines)}");
        }

        private static CoherenceOutcome Escalate(string why) =>
            new(CoherenceOutcomeKind.Escalate, Array.Empty<int>(), EscalationPrefix + why);

        private static string Numbers(IEnumerable<StepRevision> revisions) => string.Join(", ", revisions.Select(r => r.Step));
    }
}
