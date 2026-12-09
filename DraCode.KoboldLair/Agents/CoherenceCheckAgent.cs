using System.Text;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// Checks whether a plan's later steps still hold after one step changed, and rewrites only those that do not
    /// (TASK-028, FEATURE-034). No tools: it reads the material it is given.
    /// </summary>
    public class CoherenceCheckAgent : OrchestratorAgent
    {
        public CoherenceCheckAgent(ILlmProvider provider, AgentOptions? options = null) : base(provider, options)
        {
        }

        protected override List<Tool> CreateTools() => new();

        protected override string SystemPrompt => $@"You are the plan coherence check 🧭 of KoboldLair: a worker (Kobold) is executing an implementation plan step by step, one step just failed, was skipped, or finished with output later steps use, and you decide whether the later steps still hold.

{GetDepthGuidance()}

## Process
1. Read the changed step: its status, its output or error, and the files it wrote.
2. For each later step, find what it assumes about earlier work: a file, a name, an API, a format, a result.
3. Stop: list only the later steps whose assumption the changed step's evidence contradicts, each with a rewritten step; or list none.

## Rules, in priority order
1. Evidence only: a step is affected when the changed step's output, error or files show its assumption is false. A doubt, a style preference or a better idea is not a contradiction. When unsure, leave the step out.
2. All holding is the usual answer: return an empty list then. Never rewrite a step that still works.
3. A rewritten step keeps its goal and works with what now exists: the names, files and formats the changed step actually produced.
4. After a failure, rewrite a step that depended on the failed output only when it can still reach its goal without it; otherwise leave it out (it stays skipped).
5. Never add, remove or reorder steps, and never touch the changed step or anything before it.

Reply with the JSON object the message asks for, and nothing else.";

        /// <summary>The verdict, or null when the reply holds none.</summary>
        public async Task<CoherenceVerdict?> CheckAsync(string material, CancellationToken cancellationToken = default)
        {
            var prompt = material + @"

## OUTPUT (JSON only)
{ ""affected"": [ { ""step"": 4, ""assumption"": ""what step 4 assumes that the changed step contradicts, naming the evidence"", ""title"": ""the rewritten step's title"", ""description"": ""the rewritten step, concrete and atomic"", ""filesToCreate"": [], ""filesToModify"": [] } ] }
An empty ""affected"" list when every later step still holds.";
            var messages = await RunAsync(prompt, maxIterations: 1, cancellationToken);
            var text = ExtractTextFromContent(messages.LastOrDefault(m => m.Role == "assistant")?.Content);
            try
            {
                return CoherenceVerdict.Parse(ExtractJson(text));
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// <see cref="IPlanCoherenceCheck"/> on a fresh <see cref="CoherenceCheckAgent"/> per check, on the planner's model
    /// (TASK-028): it hands over the task, the changed step with what it wrote (read from the workspace, capped) and the
    /// later steps.
    /// </summary>
    public sealed class PlanCoherenceCheck : IPlanCoherenceCheck
    {
        /// <summary>A file's share of the material, and the material's whole share of files.</summary>
        public const int MaxFileChars = 6_000, MaxFilesChars = 18_000;

        private readonly Func<string?, ILlmProvider> _providerFor;
        private readonly ILogger? _logger;

        /// <param name="providerFor">The planner's model for a project id (its calls tracked as <c>plan-coherence</c>).</param>
        public PlanCoherenceCheck(Func<string?, ILlmProvider> providerFor, ILogger? logger = null)
        {
            _providerFor = providerFor;
            _logger = logger;
        }

        public async Task<CoherenceVerdict?> CheckAsync(KoboldImplementationPlan plan, ImplementationStep changed, StepStatus status,
            IReadOnlyList<ImplementationStep> later, string workingDirectory, CancellationToken cancellationToken = default)
        {
            var provider = _providerFor(plan.ProjectId);
            // Its calls count toward the task's spend (TASK-027), as the Kobold's own do
            if (provider is Birko.AI.Resilience.Services.TrackedLlmProvider tracked && !string.IsNullOrEmpty(plan.TaskId))
                tracked.TaskId = plan.TaskId;
            var agent = new CoherenceCheckAgent(provider, new AgentOptions { WorkingDirectory = workingDirectory, Verbose = false });
            try
            {
                return await agent.CheckAsync(Material(plan, changed, status, later, workingDirectory), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "The coherence check after step {Step} could not run", changed.Index);
                return null;
            }
        }

        /// <summary>What the check reads: the task, the changed step and its files, the later steps.</summary>
        public static string Material(KoboldImplementationPlan plan, ImplementationStep changed, StepStatus status,
            IReadOnlyList<ImplementationStep> later, string workingDirectory)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## TASK").AppendLine(plan.TaskDescription).AppendLine();
            sb.AppendLine($"## CHANGED STEP {changed.Index} — {status.ToString().ToLowerInvariant()}");
            sb.AppendLine($"Title: {changed.Title}").AppendLine($"Planned: {changed.Description}");
            Files(sb, "Planned to create", changed.FilesToCreate);
            Files(sb, "Planned to modify", changed.FilesToModify);
            if (!string.IsNullOrWhiteSpace(changed.Output))
                sb.AppendLine($"Output: {changed.Output}");
            if (!string.IsNullOrWhiteSpace(changed.ErrorMessage))
                sb.AppendLine($"Error: {changed.ErrorMessage}");
            sb.AppendLine();

            var budget = MaxFilesChars;
            foreach (var file in changed.FilesToCreate.Concat(changed.FilesToModify).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (budget <= 0)
                    break;
                var text = Read(workingDirectory, file);
                if (text == null)
                {
                    sb.AppendLine($"### {file}: not found in the workspace").AppendLine();
                    continue;
                }
                var take = Math.Min(Math.Min(text.Length, MaxFileChars), budget);
                budget -= take;
                sb.AppendLine($"### {file}").AppendLine("```").AppendLine(text[..take] + (take < text.Length ? "\n… (cut)" : "")).AppendLine("```").AppendLine();
            }

            sb.AppendLine("## LATER STEPS");
            foreach (var step in later)
            {
                var state = step.Status == StepStatus.Skipped ? " — skipped because the step it depends on failed" : "";
                sb.AppendLine($"### Step {step.Index}: {step.Title}{state}").AppendLine(step.Description);
                Files(sb, "Creates", step.FilesToCreate);
                Files(sb, "Modifies", step.FilesToModify);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private static void Files(StringBuilder sb, string label, IReadOnlyCollection<string> files)
        {
            if (files.Count > 0)
                sb.AppendLine($"{label}: {string.Join(", ", files)}");
        }

        /// <summary>A file of the workspace, never outside it; null when it is not there.</summary>
        private static string? Read(string workingDirectory, string file)
        {
            try
            {
                var root = Path.GetFullPath(workingDirectory);
                var full = Path.GetFullPath(Path.Combine(root, file));
                var inside = full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                return inside && File.Exists(full) ? File.ReadAllText(full) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
