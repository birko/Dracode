using System.Text;
using Birko.AI.Providers;
using DraCode.KoboldLair.Agents;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services.Checks
{
    /// <summary>
    /// The conventions checker (TASK-219, FEATURE-078 D8; the lifecycle's verify-conventions): holds a finished task's change
    /// to the conventions and hard-to-reverse choices Wyrm recorded for its project (TASK-215, <see cref="ProjectConventions"/>),
    /// each finding naming the record it breaks. Vocabulary and retired records are not rules here. It reads the active
    /// records from the project folder, then the change (<see cref="TaskMaterial.ChangeAsync"/>), and runs after the
    /// correctness check and before the comment check. A project with nothing recorded passes without a model call; with
    /// records and no model it cannot run, and the task goes to a person.
    /// </summary>
    public sealed class ConventionsChecker : ITaskChecker
    {
        private readonly Func<string, ILlmProvider?> _providerFor;
        private readonly Func<string, string?> _projectFolderFor;
        private readonly ILogger? _logger;

        /// <param name="providerFor">The model the check runs with, for a project.</param>
        /// <param name="projectFolderFor">The project's folder, where its records are, or null when unknown.</param>
        public ConventionsChecker(Func<string, ILlmProvider?> providerFor, Func<string, string?> projectFolderFor, ILogger? logger = null)
        {
            _providerFor = providerFor;
            _projectFolderFor = projectFolderFor;
            _logger = logger;
        }

        public string Name => "conventions";

        /// <summary>One model call over the change, after the correctness check and before the comment check.</summary>
        public int Cost => 25;

        public async Task<IReadOnlyList<TaskFinding>> CheckAsync(TaskCheckInput input, CancellationToken cancellationToken = default)
        {
            var rules = await RulesAsync(input.ProjectId);
            if (rules.Count == 0)
                return [];

            var provider = _providerFor(input.ProjectId)
                ?? throw new InvalidOperationException("no model is configured for the check");
            var material = new StringBuilder();
            material.AppendLine("### The project's recorded conventions and hard-to-reverse choices (the rules to check)");
            foreach (var rule in rules)
                material.AppendLine($"- {rule.Id}: {rule.Text} (from the specification: \"{rule.Source}\")");
            material.AppendLine();
            material.Append(await TaskMaterial.ChangeAsync(input, cancellationToken));

            var findings = await new ConventionsCheckerAgent(provider, material.ToString()).CheckAsync(input, cancellationToken);
            _logger?.LogInformation("Conventions check on task {TaskId}: {Count} finding(s) against {Rules} record(s)",
                input.Task.Id[..Math.Min(8, input.Task.Id.Length)], findings.Count, rules.Count);
            return findings;
        }

        /// <summary>The project's active conventions and choices; none when it has no folder or no records.</summary>
        private async Task<IReadOnlyList<ConventionEntry>> RulesAsync(string projectId)
        {
            if (_projectFolderFor(projectId) is not { Length: > 0 } folder)
                return [];
            var document = await ProjectConventions.LoadAsync(folder);
            // Only what the specification still says (TASK-240): a rule whose source it no longer holds is not enforced
            var specPath = Path.Combine(folder, "specification.md");
            var active = File.Exists(specPath)
                ? ProjectConventions.InForce(document, await SpecificationTextAsync(folder, specPath))
                : document.Entries.Where(e => e.Status == ProjectConventions.Active).ToList();
            return active.Where(e => e.Kind is "convention" or "decision").ToList();
        }

        /// <summary>The specification as Wyrm read it: its text and its features' names and descriptions.</summary>
        private static async Task<string> SpecificationTextAsync(string folder, string specPath)
        {
            var spec = new Models.Projects.Specification();
            await SpecificationService.LoadFeaturesAsync(spec, folder);
            return await File.ReadAllTextAsync(specPath) + "\n" +
                   string.Join("\n", spec.Features.Select(f => $"- **{f.Name}**: {f.Description}"));
        }
    }

    /// <summary>The agent behind <see cref="ConventionsChecker"/>: holds one finished task's change to the project's records.</summary>
    public sealed class ConventionsCheckerAgent(ILlmProvider provider, string material) : CheckerAgent(provider)
    {
        public override string Name => "conventions";
        public override int Cost => 25;

        protected override string Role => "the conventions checker: does the change follow the project's recorded conventions and choices";

        protected override string Process => @"1. Read the recorded rules: each convention and hard-to-reverse choice, by its id.
2. For each rule, find the code the change wrote that it applies to (lines the diff adds or changes, and every line of a file the task created).
3. Judge that code against the rule as written.
4. Stop: report each rule the change breaks, or nothing.";

        protected override string Rules => @"1. ""convention"": code the change wrote that breaks a recorded convention. Start the text with the rule's id (e.g. ""CONV-2"") and its words, then say how the code breaks it; name the file and line.
2. ""decision"": code the change wrote that goes against a recorded hard-to-reverse choice. Start with the choice's id (e.g. ""DEC-1""), then say what the code does instead; name the file and line.
3. Only the recorded rules count: a style you prefer, a rule the project did not record, or a term's wording is not a finding.
4. A rule that does not apply to the code at hand (another language, a part the change did not touch) is not a finding, and code the change did not write is not judged.";

        protected override Task<string> GatherAsync(Checks.TaskCheckInput input, CancellationToken cancellationToken) =>
            Task.FromResult(material);
    }
}
