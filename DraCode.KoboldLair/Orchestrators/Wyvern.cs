using Birko.VersionControl.Git;
using Birko.AI.Orchestration.Models;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// Wyvern analyzes project specifications and creates organized, dependency-aware task lists.
    /// One Wyvern per project - reads Dragon specifications, categorizes work, and creates tasks for Drakes.
    /// </summary>
    public class Wyvern
    {
        private const string AnalysisJsonFileName = "analysis.json";

        private readonly string _projectName;

        /// <summary>Database the created tasks are written to (TASK-091); set by WyvernFactory. Null = files only.</summary>
        public ITaskRepository? TaskRepository { get; set; }

        /// <summary>
        /// Whether the project uses the lifecycle layer (TASK-214): then a feature with a decision ledger is built only as far
        /// as its approved and changed decisions. Asked live, so a switch applies to the next analysis; set by
        /// <see cref="Factories.WyvernFactory"/>. Unset means off.
        /// </summary>
        public Func<bool>? LifecycleEnabled { get; set; }

        /// <summary>
        /// The analysis prompt's "New Features to Implement" section (TASK-214, FEATURE-078 D6). With the layer on, a feature
        /// with a decision ledger lists the decisions to build (approved, changed) and those not to (proposed, deferred,
        /// removed), and one with none to build is named only as not to be built yet; a feature with no ledger, or the layer
        /// off, is built whole.
        /// </summary>
        public static string FeaturesSection(IReadOnlyList<Feature> features, bool lifecycleOn)
        {
            var text = new System.Text.StringBuilder();
            text.Append("\n\n## New Features to Implement:\n\n");
            var undecided = new List<Feature>();
            foreach (var feature in features)
            {
                var build = lifecycleOn ? FeatureLedger.Buildable(feature) : null;
                if (build is { Count: 0 })
                {
                    undecided.Add(feature);
                    continue;
                }
                text.Append($"### {feature.Name} (id: {feature.Id}, Priority: {feature.Priority})\n");
                text.Append($"{feature.Description}\n\n");
                if (build == null)
                    continue;
                text.Append("Build only these decisions of this feature:\n");
                foreach (var d in build)
                    text.Append($"- {d.Id}: {d.Text}\n");
                var skip = feature.Decisions.Except(build).ToList();
                if (skip.Count > 0)
                {
                    text.Append("Do NOT build these (not decided, deferred or removed):\n");
                    foreach (var d in skip)
                        text.Append($"- {d.Id}: {d.Text} ({d.State.ToString().ToLowerInvariant()}{(d.Reason is { } r ? $": {r}" : "")})\n");
                }
                text.Append('\n');
            }
            if (undecided.Count > 0)
            {
                text.Append("## Features not decided yet (do NOT build any part of them now, even where the specification describes them):\n");
                foreach (var feature in undecided)
                    text.Append($"- {feature.Name}\n");
            }
            return text.ToString();
        }

        /// <summary>Project id the task rows carry; set by WyvernFactory together with <see cref="TaskRepository"/>.</summary>
        public string? ProjectId { get; set; }

        /// <summary>The LLM provider the analyzer agent calls.</summary>
        public Birko.AI.Providers.ILlmProvider AnalyzerProvider => _analyzerAgent.Provider;
        private readonly string _specificationPath;
        private readonly WyvernAgent _analyzerAgent;
        private readonly string _provider;
        private readonly Dictionary<string, string> _config;
        private readonly AgentOptions _options;
        private readonly string _outputPath;
        private Specification? _specification;
        private readonly object _analysisLock = new object();
        private readonly ILogger<Wyvern>? _logger;

        // Wyrm-specific provider settings (separate from Wyvern's own settings)

        // Git integration
        private readonly GitService? _gitService;

        /// <summary>
        /// Whether each feature gets a git branch (TASK-355, <see cref="Models.Projects.ProjectWorkspace.HasFeatureBranches"/>);
        /// set by <see cref="Factories.WyvernFactory"/>.
        /// </summary>
        public bool FeatureBranches { get; init; } = true;

        // For existing projects: the actual source directory, scanned instead of workspace; also the repository that holds
        // the project's feature branches, where its worktrees, the Git tab and merges look (TASK-355)
        private readonly string? _workspaceScanPath;

        private WyvernAnalysis? _analysis;

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        /// <summary>
        /// Creates a new Wyvern for a project
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <param name="specificationPath">Path to the specification file</param>
        /// <param name="analyzerAgent">The Wyvern analyzer agent</param>
        /// <param name="provider">Provider for Wyvern analysis</param>
        /// <param name="config">Configuration for Wyvern</param>
        /// <param name="options">Agent options for Wyvern</param>
        /// <param name="outputPath">Output path for task files</param>
        /// <param name="gitService">Git service for branch management (optional)</param>
        /// <param name="logger">Optional logger for diagnostics</param>
        public Wyvern(
            string projectName,
            string specificationPath,
            WyvernAgent analyzerAgent,
            string provider,
            Dictionary<string, string> config,
            AgentOptions options,
            string outputPath,
            GitService? gitService = null,
            ILogger<Wyvern>? logger = null,
            string? workspaceScanPath = null)
        {
            _projectName = projectName;
            _specificationPath = specificationPath;
            _analyzerAgent = analyzerAgent;
            _provider = provider;
            _config = config;
            _options = options;
            _outputPath = outputPath;
            _logger = logger;
            _workspaceScanPath = workspaceScanPath;

            // Use Wyrm-specific settings if provided, otherwise fall back to Wyvern's settings

            // Git integration
            _gitService = gitService;

            // Try to load existing analysis from disk
            TryLoadAnalysis();
        }

        /// <summary>
        /// Gets the path to the analysis JSON file
        /// </summary>
        private string AnalysisJsonPath => Path.Combine(_outputPath, AnalysisJsonFileName);

        /// <summary>
        /// Tries to load analysis from disk if it exists
        /// </summary>
        private void TryLoadAnalysis()
        {
            if (_analysis != null)
                return;

            try
            {
                if (File.Exists(AnalysisJsonPath))
                {
                    var json = File.ReadAllTextAsync(AnalysisJsonPath).GetAwaiter().GetResult();
                    _analysis = JsonSerializer.Deserialize<WyvernAnalysis>(json, _jsonOptions);
                }
            }
            catch
            {
                // Silently ignore load errors - will re-analyze if needed
                _analysis = null;
            }
        }

        /// <summary>
        /// Loads analysis from disk asynchronously
        /// </summary>
        /// <returns>The loaded analysis, or null if not found or failed to load</returns>
        public async Task<WyvernAnalysis?> LoadAnalysisAsync()
        {
            if (_analysis != null)
                return _analysis;

            try
            {
                if (File.Exists(AnalysisJsonPath))
                {
                    var json = await File.ReadAllTextAsync(AnalysisJsonPath);
                    _analysis = JsonSerializer.Deserialize<WyvernAnalysis>(json, _jsonOptions);
                    return _analysis;
                }
            }
            catch
            {
                // Silently ignore load errors
            }

            return null;
        }

        /// <summary>
        /// Saves the current analysis to disk
        /// </summary>
        public async Task SaveAnalysisAsync()
        {
            WyvernAnalysis? analysisToSave;
            
            lock (_analysisLock)
            {
                if (_analysis == null)
                    return;
                    
                // Take snapshot to avoid holding lock during I/O
                analysisToSave = _analysis;
            }

            try
            {
                // Ensure output directory exists
                Directory.CreateDirectory(_outputPath);

                var json = JsonSerializer.Serialize(analysisToSave, _jsonOptions);
                await File.WriteAllTextAsync(AnalysisJsonPath, json);
            }
            catch
            {
                // Silently ignore save errors - analysis is still in memory
            }
        }

        /// <summary>
        /// Loads specification and checks for new features
        /// </summary>
        public async Task<List<Feature>> GetNewFeaturesAsync(Specification specification)
        {
            _specification = specification;
            return specification.Features.Where(f => f.Status == FeatureStatus.Ready).ToList();
        }

        /// <summary>
        /// What the analysis is told about features still being drafted (TASK-381): the specification may describe them, and
        /// they are not built until the person marks them Ready. Empty with none.
        /// </summary>
        public static string DraftsSection(IEnumerable<Feature> features)
        {
            var drafts = features.Where(f => f.Status == FeatureStatus.Draft).Select(f => $"- {f.Name}\n").ToList();
            return drafts.Count == 0 ? "" :
                "\n\n## Features still being drafted (do NOT build any part of them now, even where the specification describes them):\n" +
                string.Concat(drafts);
        }

        private string DraftsHint() => _specification?.Features.Count(f => f.Status == FeatureStatus.Draft) is > 0 and var drafts
            ? $" ({drafts} feature(s) are still Draft and are not built until marked Ready)" : "";

        /// <summary>
        /// Marks features as assigned to Wyvern and creates git branches for each feature (async version)
        /// </summary>
        public async Task AssignFeaturesAsync(List<Feature> features)
        {
            foreach (var feature in features)
            {
                feature.Status = FeatureStatus.AssignedToWyvern;
                feature.UpdatedAt = DateTime.UtcNow;

                // Create git branch for the feature if git is available
                await CreateFeatureBranchAsync(feature);
            }
        }

        /// <summary>
        /// Marks features as assigned to Wyvern and creates git branches for each feature
        /// Note: Prefer AssignFeaturesAsync() for non-blocking operation.
        /// </summary>
        public void AssignFeatures(List<Feature> features)
        {
            AssignFeaturesAsync(features).ConfigureAwait(false).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Creates a git branch for a feature
        /// </summary>
        private async Task CreateFeatureBranchAsync(Feature feature)
        {
            if (_gitService == null || !FeatureBranches)
                return;

            try
            {
                if (!await _gitService.IsGitInstalledAsync())
                    return;

                var repository = _workspaceScanPath ?? _outputPath;
                if (!await _gitService.IsRepositoryAsync(repository))
                    return;

                // Create branch name: feature/{id}-{sanitized-name}
                // A feature with no branch of its own never takes one that exists: after a reset the old branch still holds
                // the code of the earlier build, and git would have reused it silently (TASK-375)
                var baseName = ProjectGit.CreateFeatureBranchName(feature.Id, feature.Name);
                var branchName = feature.GitBranch ?? baseName;
                for (var n = 2; feature.GitBranch == null && await _gitService.BranchExistsAsync(repository, branchName); n++)
                    branchName = $"{baseName}-{n}";

                // Create the branch
                var created = await _gitService.TryCreateBranchAsync(repository, branchName, _logger);
                if (created)
                {
                    feature.GitBranch = branchName;
                }
            }
            catch
            {
                // Silently ignore git errors - don't fail the workflow
            }
        }

        /// <summary>
        /// Gets the git branch name for a feature
        /// </summary>
        public string? GetFeatureBranch(string featureId)
        {
            return _specification?.Features.FirstOrDefault(f => f.Id == featureId)?.GitBranch;
        }

        /// <summary>
        /// Gets the feature name by its ID
        /// </summary>
        public string? GetFeatureNameById(string featureId)
        {
            return _specification?.Features.FirstOrDefault(f => f.Id == featureId)?.Name;
        }

        private readonly HashSet<string> _areasWithoutNewTasks = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Areas of the last <see cref="CreateTasksAsync"/> whose tasks all existed already, so no task file was written
        /// </summary>
        public IReadOnlyCollection<string> AreasWithoutNewTasks => _areasWithoutNewTasks;

        private static readonly System.Text.RegularExpressions.Regex TaskLine =
            new(@"^\[(?<id>[^\]]+)\]\s*(?<name>.*?)(?:\s*\(depends on:[^)]*\))?\s*$");

        /// <summary>
        /// The tasks already written to a project's task files (<c>tasks/*-tasks.md</c>): Wyvern id, name and status
        /// </summary>
        public static List<(string Id, string Name, TaskStatus Status)> LoadExistingTaskSummaries(string outputPath)
        {
            var summaries = new List<(string Id, string Name, TaskStatus Status)>();
            var taskDir = Path.Combine(outputPath, "tasks");
            if (!Directory.Exists(taskDir))
                return summaries;

            foreach (var file in Directory.GetFiles(taskDir, "*-tasks.md"))
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(file);
                foreach (var record in tracker.GetAllTasks())
                {
                    var match = TaskLine.Match(record.Task);
                    if (match.Success)
                        summaries.Add((match.Groups["id"].Value, match.Groups["name"].Value, record.Status));
                }
            }
            return summaries;
        }

        private static string NormalizeTaskName(string name) =>
            System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

        /// <summary>
        /// Links each analysed task to the feature its <c>featureId</c> names. A reply that echoes the feature's name
        /// instead of its id is accepted on an exact (case-insensitive) match; anything else unlinks the task. Each
        /// linked task id is added to its feature's <see cref="Feature.TaskIds"/>.
        /// </summary>
        /// <summary>
        /// Saves what the analysis changed on the features (TASK-244): the analysis held its copy for as long as the model
        /// took, so it is re-applied by feature id to what is on disk now (the task ids it linked, and the assignment and
        /// branch of the features it covered), alone on the project. A feature added or changed meanwhile is kept, one
        /// removed meanwhile stays removed.
        /// </summary>
        private async Task SaveAnalyzedFeaturesAsync(IReadOnlyCollection<Feature> covered)
        {
            var specification = _specification!;
            var linked = specification.Features.Where(f => f.TaskIds.Count > 0).ToDictionary(f => f.Id, f => f.TaskIds.ToList());
            var assigned = covered.ToDictionary(f => f.Id, f => (f.Status, f.GitBranch, f.UpdatedAt));
            await SpecificationService.EditAsync(specification, async () =>
            {
                foreach (var feature in specification.Features)
                {
                    if (linked.TryGetValue(feature.Id, out var taskIds))
                        foreach (var taskId in taskIds.Where(t => !feature.TaskIds.Contains(t)))
                            feature.TaskIds.Add(taskId);
                    if (assigned.TryGetValue(feature.Id, out var change))
                    {
                        feature.Status = change.Status;
                        feature.GitBranch = change.GitBranch ?? feature.GitBranch;
                        feature.UpdatedAt = change.UpdatedAt;
                    }
                }
                await SpecificationService.PersistFeaturesAsync(specification);
                return true;
            });
        }

        public static void LinkTasksToFeatures(WyvernAnalysis analysis, IReadOnlyCollection<Feature> features)
        {
            foreach (var task in analysis.Areas.SelectMany(area => area.Tasks))
            {
                if (string.IsNullOrWhiteSpace(task.FeatureId))
                {
                    task.FeatureId = null;
                    continue;
                }

                var feature = features.FirstOrDefault(f => string.Equals(f.Id, task.FeatureId, StringComparison.Ordinal))
                    ?? features.FirstOrDefault(f => string.Equals(f.Name, task.FeatureId.Trim(), StringComparison.OrdinalIgnoreCase));

                task.FeatureId = feature?.Id;
                if (feature != null && !feature.TaskIds.Contains(task.Id))
                    feature.TaskIds.Add(task.Id);
            }
        }

        /// <summary>
        /// Gets feature completion report
        /// </summary>
        public string GetFeatureStatusReport()
        {
            if (_specification == null)
                return "No specification loaded.";

            var report = new System.Text.StringBuilder();
            report.AppendLine("# Feature Status Report");
            report.AppendLine();

            var grouped = _specification.Features.GroupBy(f => f.Status);

            foreach (var group in grouped.OrderBy(g => g.Key))
            {
                report.AppendLine($"## {group.Key} ({group.Count()})");
                report.AppendLine();

                foreach (var feature in group)
                {
                    var taskCount = feature.TaskIds.Count;
                    var displayStatus = group.Key;

                    var icon = displayStatus switch
                    {
                        FeatureStatus.Draft => "📝",
                        FeatureStatus.Ready => "✅",
                        FeatureStatus.AssignedToWyvern => "📋",
                        FeatureStatus.InProgress => "🔨",
                        FeatureStatus.Completed => "🎉",
                        _ => "❓"
                    };

                    report.AppendLine($"{icon} **{feature.Name}** (Priority: {feature.Priority})");
                    report.AppendLine($"   {feature.Description}");
                    report.AppendLine($"   Tasks: {taskCount}");
                    report.AppendLine();
                }
            }

            return report.ToString();
        }

        /// <summary>
        /// Scans the workspace directory to build a project structure map.
        /// Excludes common build/cache directories.
        /// </summary>
        private ProjectStructure ScanWorkspaceStructure()
        {
            var structure = new ProjectStructure();
            var excludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".git", ".worktrees", "node_modules", "bin", "obj", ".vs", ".vscode",
                "dist", "build", "target", "__pycache__", ".next", ".nuxt"
            };

            // Use workspace scan path if set (existing projects), otherwise default to output path
            var scanPath = _workspaceScanPath ?? _outputPath;

            try
            {
                if (Directory.Exists(scanPath))
                {
                    var files = Directory.GetFiles(scanPath, "*.*", SearchOption.AllDirectories)
                        .Select(f => Path.GetRelativePath(scanPath, f))
                        .Where(f => !excludedDirs.Any(d => f.Split(Path.DirectorySeparatorChar).Contains(d)))
                        .OrderBy(f => f)
                        .ToList();

                    structure.ExistingFiles = files;
                }
            }
            catch
            {
                // If scanning fails, continue with empty structure
            }

            return structure;
        }

        /// <summary>
        /// Analyzes project structure using LLM to extract conventions and guidelines.
        /// If no existing files, uses the structure proposed by Wyvern analysis.
        /// </summary>
        private async Task<ProjectStructure> AnalyzeProjectStructureAsync(ProjectStructure scannedStructure, string specificationContent, ProjectStructure? proposedStructure = null,
            CancellationToken cancellationToken = default)
        {
            // If we have a proposed structure from Wyvern analysis, use it as the base
            if (proposedStructure != null)
            {
                // For new projects with no files, use the proposed structure directly
                if (!scannedStructure.ExistingFiles.Any())
                {
                    return proposedStructure;
                }

                // For existing projects, merge proposed with scanned
                // Scanned files take precedence, but we keep proposed guidelines
                proposedStructure.ExistingFiles = scannedStructure.ExistingFiles;
                return proposedStructure;
            }

            // Fallback: No proposed structure, scan existing files if available
            if (!scannedStructure.ExistingFiles.Any())
            {
                // No files yet and no proposed structure - return basic structure
                return scannedStructure;
            }

            var structurePrompt = $@"Analyze this project's file structure and provide organization guidelines.

EXISTING FILES:
{string.Join("\n", scannedStructure.ExistingFiles.Take(100))}

SPECIFICATION:
{specificationContent}

Respond with ONLY valid JSON (no markdown, no explanations):
{{
  ""namingConventions"": {{
    ""<kind of file or name, in this project's languages>"": ""<the convention its stack uses>""
  }},
  ""directoryPurposes"": {{
    ""<folder>/"": ""<what it holds>""
  }},
  ""fileLocationGuidelines"": {{
    ""<kind of file>"": ""<the folder it goes in>""
  }},
  ""architectureNotes"": ""Brief notes about project architecture and organization""
}}";

            try
            {
                var jsonContent = await _analyzerAgent.AnalyzeSpecificationAsync(structurePrompt, cancellationToken: cancellationToken);

                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                };

                var analyzedStructure = JsonSerializer.Deserialize<ProjectStructure>(jsonContent, options);
                if (analyzedStructure != null)
                {
                    // Merge with scanned files
                    analyzedStructure.ExistingFiles = scannedStructure.ExistingFiles;
                    return analyzedStructure;
                }
            }
            catch
            {
                // If LLM analysis fails, return scanned structure. So does a cancelled one: the features are marked planned by
                // now, and the analysis holding their tasks must still be saved (TASK-388)
            }

            return scannedStructure;
        }

        /// <summary>
        /// Analyzes the specification and creates organized task structure.
        /// Includes new features and optional Wyrm recommendations in the analysis context.
        /// </summary>
        /// <param name="specification">Optional specification to analyze</param>
        /// <param name="wyrmRecommendation">Optional Wyrm pre-analysis recommendations to guide Wyvern</param>
        /// <param name="answers">A person's answers to this analysis's earlier questions, which the prompt carries (TASK-170).</param>
        /// <param name="mayAsk">
        /// Whether the reply may ask a person instead of planning (TASK-170, FEATURE-078 D26). An analysis that asks returns its
        /// <see cref="WyvernAnalysis.Questions"/> and no tasks, and leaves <see cref="Analysis"/> as it was; questions in a reply
        /// that may not ask are dropped.
        /// </param>
        /// <param name="cancellationToken">
        /// Ends the model calls that make the analysis (TASK-388), with nothing changed; once its reply is read, the analysis is
        /// finished and saved.
        /// </param>
        public async Task<WyvernAnalysis> AnalyzeProjectAsync(Specification? specification = null, WyrmRecommendation? wyrmRecommendation = null,
            IReadOnlyList<(string Question, string Answer)>? answers = null, bool mayAsk = false, CancellationToken cancellationToken = default)
        {
            if (specification != null)
            {
                _specification = specification;
            }

            if (!File.Exists(_specificationPath))
            {
                throw new FileNotFoundException($"Specification not found: {_specificationPath}");
            }

            var specContent = await File.ReadAllTextAsync(_specificationPath);

            var newFeatures = _specification?.Features.Where(f => f.Status == FeatureStatus.Ready).ToList() ?? new List<Feature>();

            // Build enhanced prompt with features and Wyrm recommendations
            var prompt = specContent;
            
            var lifecycleOn = LifecycleEnabled?.Invoke() ?? false;
            if (newFeatures.Any())
                prompt += FeaturesSection(newFeatures, lifecycleOn);
            prompt += DraftsSection(_specification?.Features ?? []);
            // A feature with a ledger and nothing decided to build waits, Ready, for its decisions (TASK-214)
            if (lifecycleOn)
                newFeatures = newFeatures.Where(f => FeatureLedger.Buildable(f) is not { Count: 0 }).ToList();

            // On re-analysis, show the work already planned so the model adds only what the new features need, or, with none,
            // what a changed specification asks and no task covers (TASK-354)
            var existingTasks = LoadExistingTaskSummaries(_outputPath);
            if (existingTasks.Any())
            {
                prompt += newFeatures.Count > 0
                    ? "\n\n## Existing Tasks (already planned — do NOT re-emit; create tasks only for New Features):\n\n"
                    : "\n\n## Existing Tasks (already planned — do NOT re-emit; create tasks only for what the specification asks and " +
                      "none of these covers; when they cover all of it, answer with \"areas\": []):\n\n";
                foreach (var existing in existingTasks)
                {
                    prompt += $"- [{existing.Id}] {existing.Name} — {existing.Status}\n";
                }
            }

            // Add Wyrm recommendations as hints
            if (wyrmRecommendation != null)
            {
                prompt += "\n\n## Wyrm Pre-Analysis Recommendations:\n\n";
                prompt += $"**Analysis Summary:** {wyrmRecommendation.AnalysisSummary}\n\n";
                
                if (wyrmRecommendation.RecommendedLanguages.Any())
                {
                    prompt += $"**Recommended Languages:** {string.Join(", ", wyrmRecommendation.RecommendedLanguages)}\n\n";
                }
                
                if (wyrmRecommendation.TechnicalStack.Any())
                {
                    prompt += $"**Technical Stack:** {string.Join(", ", wyrmRecommendation.TechnicalStack)}\n\n";
                }
                
                if (wyrmRecommendation.RecommendedAgentTypes.Any())
                {
                    prompt += "**Recommended Agent Types:**\n";
                    foreach (var kvp in wyrmRecommendation.RecommendedAgentTypes)
                    {
                        prompt += $"- {kvp.Key}: `{kvp.Value}`\n";
                    }
                    prompt += "\n";
                }
                
                if (wyrmRecommendation.SuggestedAreas.Any())
                {
                    prompt += $"**Suggested Task Areas:** {string.Join(", ", wyrmRecommendation.SuggestedAreas)}\n\n";
                }
                
                prompt += $"**Estimated Complexity:** {wyrmRecommendation.Complexity}\n\n";
                
                if (!string.IsNullOrEmpty(wyrmRecommendation.Notes))
                {
                    prompt += $"**Additional Notes:** {wyrmRecommendation.Notes}\n\n";
                }

                if (wyrmRecommendation.Constraints.Any())
                {
                    prompt += "**⛔ Constraints (from pre-analysis — MUST be preserved in your analysis):**\n";
                    foreach (var constraint in wyrmRecommendation.Constraints)
                    {
                        prompt += $"- {constraint}\n";
                    }
                    prompt += "\n";
                }

                if (wyrmRecommendation.OutOfScope.Any())
                {
                    prompt += "**Out of Scope (do NOT create tasks for these):**\n";
                    foreach (var item in wyrmRecommendation.OutOfScope)
                    {
                        prompt += $"- {item}\n";
                    }
                    prompt += "\n";
                }

                prompt += "Use these recommendations as guidance for your analysis, but feel free to adjust based on the full specification.\n\n";
            }

            if (answers is { Count: > 0 })
            {
                prompt += "\n\n## A person's answers to your earlier questions (use them; do not ask again):\n\n";
                foreach (var (question, answer) in answers)
                {
                    prompt += $"- Q: {question}\n  A: {answer}\n";
                }
            }

            // A changed specification may need no new task: everything is planned and no feature waits for its tasks (TASK-354)
            var mayAddNothing = existingTasks.Count > 0 && newFeatures.Count == 0;

            string analysisJson;
            var webProject = WebStack.Names(wyrmRecommendation);
            try
            {
                if (AnalyzesInParts)
                    analysisJson = await AnalyzeInPartsAsync(prompt, mayAsk, webProject, mayAddNothing, cancellationToken);
                else
                {
                    try
                    {
                        analysisJson = await _analyzerAgent.AnalyzeSpecificationAsync(prompt, mayAsk, webProject, cancellationToken);
                    }
                    catch (AnalysisCutException cut)
                    {
                        // The breakdown does not fit one reply on this model (TASK-329): made in parts, now and from now on
                        _logger?.LogWarning("Wyvern's analysis of {ProjectName} was cut at {Characters} characters; producing it in parts",
                            _projectName, cut.CharactersReceived);
                        AnalyzesInParts = true;
                        analysisJson = await AnalyzeInPartsAsync(prompt, mayAsk, webProject, mayAddNothing, cancellationToken);
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                LogUnusableReply(ex.Message);
                throw;
            }

            // A reply that is not valid JSON is asked to be repaired once, with the parser's error (TASK-265): a quoted
            // phrase of the specification copied unescaped broke whole analyses
            WyvernAnalysis? first;
            try
            {
                first = JsonSerializer.Deserialize<WyvernAnalysis>(analysisJson, _jsonOptions);
            }
            catch (JsonException ex)
            {
                LogUnusableReply($"invalid JSON, asking for a repair: {ex.Message}");
                try
                {
                    analysisJson = await _analyzerAgent.RepairJsonAsync(analysisJson, ex.Message, cancellationToken);
                }
                catch (InvalidOperationException repairFailed)
                {
                    LogUnusableReply(repairFailed.Message);
                    throw new InvalidOperationException($"Failed to parse Wyvern analysis JSON: {ex.Message}");
                }
                first = null;
            }

            try
            {
                var parsed = first ?? JsonSerializer.Deserialize<WyvernAnalysis>(analysisJson, _jsonOptions)
                    ?? throw new InvalidOperationException("Failed to parse Wyvern analysis");

                var asked = mayAsk && parsed.Questions is { Count: > 0 };
                parsed.Questions = mayAsk ? Askable(parsed.Questions) : new List<WyvernQuestion>();
                if (parsed.Questions.Count > 0)
                {
                    _logger?.LogInformation("❓ Wyvern asks {Count} question(s) for project {ProjectName} instead of planning",
                        parsed.Questions.Count, _projectName);
                    return parsed;
                }
                // It asked instead of planning and no question can be put to a person: it plans without asking (TASK-387)
                if (asked && parsed.Areas.All(a => a.Tasks.Count == 0))
                {
                    _logger?.LogWarning("None of Wyvern's questions for project {ProjectName} can be asked; analysing again without questions", _projectName);
                    return await AnalyzeProjectAsync(specification, wyrmRecommendation, answers, mayAsk: false, cancellationToken);
                }

                // A reply that parses but carries no tasks is not "nothing to do" — it is a reply we could not use, unless
                // the project is planned already, no feature waits for tasks and the reply is an analysis (TASK-354)
                if (parsed.Areas.All(a => a.Tasks.Count == 0))
                {
                    if (!mayAddNothing || !NamesAreas(analysisJson))
                    {
                        LogUnusableReply("analysis has no tasks");
                        throw new InvalidOperationException(
                            "Wyvern analysis contained no tasks — the model reply was empty or not in the expected shape" + DraftsHint());
                    }
                    _logger?.LogInformation("Wyvern's re-analysis of {ProjectName} adds no task to the {Count} planned", _projectName, existingTasks.Count);
                    await KeepPlannedWorkAsync(parsed);
                }
                else
                {
                    SettleTaskIds(parsed, existingTasks);
                }
                parsed.TotalTasks = parsed.Areas.Sum(a => a.Tasks.Count); // counted, not what the model says (TASK-387)

                _analysis = parsed;

                // Link tasks to features, then assign only the features that received a task: one the model left
                // without work stays Ready, so the next analysis offers it again. Persist once — the sidecar is what
                // the next analysis, Drake's branch choice and Sage read.
                if (_specification != null)
                {
                    LinkTasksToFeatures(_analysis, _specification.Features.Where(f => f.Status != FeatureStatus.Draft).ToList());

                    var linkedFeatureIds = _analysis.Areas.SelectMany(a => a.Tasks)
                        .Where(t => t.FeatureId != null).Select(t => t.FeatureId!).ToHashSet();
                    var covered = newFeatures.Where(f => linkedFeatureIds.Contains(f.Id)).ToList();
                    foreach (var missed in newFeatures.Except(covered))
                    {
                        _logger?.LogWarning("Wyvern produced no task for feature {Feature} ({FeatureId}); it stays Ready for the next analysis",
                            missed.Name, missed.Id);
                    }

                    await AssignFeaturesAsync(covered);
                    if (covered.Any() || linkedFeatureIds.Any())
                        await SaveAnalyzedFeaturesAsync(covered);
                }

                _analysis.AnalyzedAt = DateTime.UtcNow;
                _analysis.SpecificationPath = _specificationPath;

                // Extract proposed structure from analysis if available
                var proposedStructure = _analysis.Structure;

                // Scan and analyze project structure
                var scannedStructure = ScanWorkspaceStructure();
                _analysis.Structure = await AnalyzeProjectStructureAsync(scannedStructure, specContent, proposedStructure, cancellationToken);

                // Link features to analysis
                if (_specification != null)
                {
                    _analysis.ProcessedFeatures = _specification.Features
                        .Where(f => f.Status == FeatureStatus.AssignedToWyvern)
                        .Select(f => f.Id)
                        .ToList();
                }

                // Gap 9 fix: Programmatic constraint merge — if Wyvern's LLM failed to preserve
                // Wyrm constraints in its analysis, copy them over directly to guarantee propagation.
                if (wyrmRecommendation != null)
                {
                    if (wyrmRecommendation.Constraints.Any())
                    {
                        foreach (var constraint in wyrmRecommendation.Constraints)
                        {
                            if (!_analysis.Constraints.Contains(constraint, StringComparer.OrdinalIgnoreCase))
                            {
                                _analysis.Constraints.Add(constraint);
                            }
                        }
                    }

                    if (wyrmRecommendation.OutOfScope.Any())
                    {
                        foreach (var item in wyrmRecommendation.OutOfScope)
                        {
                            if (!_analysis.OutOfScope.Contains(item, StringComparer.OrdinalIgnoreCase))
                            {
                                _analysis.OutOfScope.Add(item);
                            }
                        }
                    }
                }

                // Validate and fix task dependencies
                ValidateAndFixTaskDependencies(_analysis);

                // Persist analysis to disk for recovery after restart
                await SaveAnalysisAsync();

                return _analysis;
            }
            catch (JsonException ex)
            {
                LogUnusableReply($"invalid JSON after the repair: {ex.Message}");
                throw new InvalidOperationException($"Failed to parse Wyvern analysis JSON: {ex.Message}");
            }
        }

        /// <summary>
        /// Ids unique over the reply and the tasks already written (TASK-387), before features, coverage and task files read
        /// them. A task is a written one when both id and name say so, or when a Done one has its name.
        /// </summary>
        private void SettleTaskIds(WyvernAnalysis analysis, List<(string Id, string Name, TaskStatus Status)> written)
        {
            (analysis.RequirementsCoverage, var changes) = WyvernAnalysisParts.SettleIds(analysis.Areas, analysis.RequirementsCoverage,
                written.Select(w => w.Id), task =>
                {
                    var name = NormalizeTaskName(task.Name);
                    var same = written.Where(w => NormalizeTaskName(w.Name) == name).ToList();
                    return same.FirstOrDefault(w => w.Id.Equals(task.Id, StringComparison.OrdinalIgnoreCase)).Id
                        ?? same.FirstOrDefault(w => w.Status == TaskStatus.Done).Id;
                });
            foreach (var change in changes)
                _logger?.LogInformation("Wyvern's analysis of {ProjectName}, task {Change}", _projectName, change);
        }

        /// <summary>
        /// Carries the planned tasks of the last analysis into one that adds none (TASK-354): <c>analysis.json</c> holds
        /// their descriptions and test plans, and the empty one would replace it.
        /// </summary>
        private async Task KeepPlannedWorkAsync(WyvernAnalysis analysis)
        {
            if (await LoadAnalysisAsync() is not { } planned)
                return;
            analysis.Areas = planned.Areas;
            foreach (var (requirement, task) in planned.RequirementsCoverage)
                analysis.RequirementsCoverage.TryAdd(requirement, task);
        }

        /// <summary>Whether a reply has the analysis's <c>areas</c> list, empty or not; <c>{}</c> is no analysis.</summary>
        private static bool NamesAreas(string analysisJson)
        {
            using var reply = JsonDocument.Parse(analysisJson,
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return reply.RootElement.EnumerateObject().Any(p =>
                p.Name.Equals("areas", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array);
        }

        /// <summary>
        /// Whether this project's analyses are made in parts (TASK-329): set when a whole breakdown was cut at the model's
        /// output limit, so the next analysis does not spend a call on a reply that cannot fit.
        /// </summary>
        public bool AnalyzesInParts { get; set; }

        /// <summary>
        /// An analysis made in parts (TASK-329), for a breakdown larger than one reply: the outline (structure, areas,
        /// constraints, requirements, any questions), then each area's tasks given the tasks written before, merged into
        /// one analysis with ids unique across the areas (<see cref="WyvernAnalysisParts"/>); requirements no area covered
        /// get one more reply. Each part not valid JSON is repaired once, as the one reply is. Returns the analysis as
        /// JSON, read on as the one reply's is. An area cut at the output limit is written in batches (TASK-331); a batch still
        /// cut at the smallest size, or another part cut, fails as <see cref="AnalysisCutException"/>.
        /// </summary>
        private async Task<string> AnalyzeInPartsAsync(string prompt, bool mayAsk, bool webProject, bool mayAddNothing,
            CancellationToken cancellationToken)
        {
            var outline = await ParsePartAsync<WyvernOutline>(await _analyzerAgent.AnalyzeOutlineAsync(prompt, mayAsk, webProject, cancellationToken), "outline", cancellationToken);
            var analysis = WyvernAnalysisParts.Start(outline);
            // Questions that cannot be asked do not stop an outline that plans; one that only asks is made again by the caller
            if (mayAsk && outline.Questions.Count > 0 && (outline.Areas.Count == 0 || Askable(outline.Questions).Count > 0))
            {
                analysis.Questions = outline.Questions;
                return JsonSerializer.Serialize(analysis, _jsonOptions);
            }
            // A real outline that plans no area has nothing to add (TASK-354)
            if (outline.Areas.Count == 0 && mayAddNothing && outline.Requirements.Count > 0)
                return JsonSerializer.Serialize(analysis, _jsonOptions);
            if (outline.Areas.Count == 0)
                throw new InvalidOperationException("Wyvern's outline for an analysis in parts named no areas" + DraftsHint());

            var plan = WyvernAnalysisParts.PlanText(outline);
            foreach (var area in outline.Areas)
            {
                AreaTasksPart part;
                try
                {
                    part = await ParsePartAsync<AreaTasksPart>(await _analyzerAgent.AnalyzeAreaAsync(prompt, plan, area.Name, area.Scope,
                        WyvernAnalysisParts.WrittenText(analysis), webProject, cancellationToken: cancellationToken), $"area {area.Name}", cancellationToken);
                }
                catch (AnalysisCutException)
                {
                    _logger?.LogInformation("Wyvern's tasks for area {Area} of {ProjectName} were cut at the output limit; writing them in batches",
                        area.Name, _projectName);
                    await AnalyzeAreaInBatchesAsync(analysis, prompt, plan, area, webProject, cancellationToken);
                    continue;
                }
                WyvernAnalysisParts.Add(analysis, area.Name, part.Tasks, part.RequirementsCoverage);
            }

            var uncovered = WyvernAnalysisParts.Uncovered(analysis, outline.Requirements);
            if (uncovered.Count > 0)
            {
                _logger?.LogInformation("Wyvern's analysis in parts left {Count} requirement(s) uncovered; asking for their tasks: {Requirements}",
                    uncovered.Count, string.Join("; ", uncovered));
                var gaps = await ParsePartAsync<GapTasksPart>(await _analyzerAgent.AnalyzeGapsAsync(prompt, plan, uncovered,
                    WyvernAnalysisParts.WrittenText(analysis), webProject, cancellationToken), "uncovered requirements", cancellationToken);
                WyvernAnalysisParts.Add(analysis, gaps.Areas, gaps.RequirementsCoverage);
                var still = WyvernAnalysisParts.Uncovered(analysis, outline.Requirements);
                if (still.Count > 0)
                    _logger?.LogWarning("Wyvern's analysis of {ProjectName} covers no task for: {Requirements}",
                        _projectName, string.Join("; ", still));
            }

            return JsonSerializer.Serialize(analysis, _jsonOptions);
        }

        /// <summary>The tasks an area's first batch asks for, when its tasks did not fit one reply (TASK-331).</summary>
        internal const int AreaBatchSize = 8;

        /// <summary>The smallest batch asked for: a batch of this many still cut fails the analysis as cut.</summary>
        internal const int MinAreaBatchSize = 2;

        /// <summary>The most batches one area is written in; past it the area keeps what was written, logged.</summary>
        internal const int MaxAreaBatches = 25;

        /// <summary>
        /// An area whose tasks did not fit one reply, written in batches (TASK-331): each batch at most a number of its
        /// tasks not written yet, given every task written so far (the area's earlier batches included), until a batch
        /// says the area has none left, writes none, or writes only tasks already written. A batch cut at the output limit is asked again at half the size, down
        /// to <see cref="MinAreaBatchSize"/>, after which the cut fails the analysis. Each batch is merged as an area's reply
        /// is, so ids stay unique and a batch's dependencies on the area's earlier tasks hold.
        /// </summary>
        private async Task AnalyzeAreaInBatchesAsync(WyvernAnalysis analysis, string prompt, string plan, OutlineArea area, bool webProject,
            CancellationToken cancellationToken)
        {
            var size = AreaBatchSize;
            for (var batches = 0; batches < MaxAreaBatches; )
            {
                AreaTasksPart part;
                try
                {
                    part = await ParsePartAsync<AreaTasksPart>(await _analyzerAgent.AnalyzeAreaAsync(prompt, plan, area.Name, area.Scope,
                        WyvernAnalysisParts.WrittenText(analysis), webProject, size, cancellationToken), $"area {area.Name}, a batch of {size}", cancellationToken);
                }
                catch (AnalysisCutException) when (size > MinAreaBatchSize)
                {
                    size = Math.Max(MinAreaBatchSize, size / 2);
                    continue;
                }
                catch (AnalysisCutException)
                {
                    _logger?.LogWarning("Wyvern's tasks for area {Area} of {ProjectName} were cut at the output limit even {Size} at a time",
                        area.Name, _projectName, size);
                    throw;
                }
                batches++;
                var written = analysis.Areas.SelectMany(a => a.Tasks).Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (part.Tasks.Count > 0 && part.Tasks.All(t => written.Contains(t.Id)))
                {
                    _logger?.LogWarning("Wyvern's batch for area {Area} of {ProjectName} only wrote tasks already written; the area ends there",
                        area.Name, _projectName);
                    return;
                }
                WyvernAnalysisParts.Add(analysis, area.Name, part.Tasks, part.RequirementsCoverage);
                if (!part.More || part.Tasks.Count == 0)
                    return;
            }
            _logger?.LogWarning("Wyvern's area {Area} of {ProjectName} still had tasks left after {Batches} batches; keeping what was written",
                area.Name, _projectName, MaxAreaBatches);
        }

        /// <summary>A part of an analysis in parts, read as the one reply is: repaired once when it is not valid JSON.</summary>
        private async Task<T> ParsePartAsync<T>(string json, string part, CancellationToken cancellationToken) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(json, _jsonOptions)
                    ?? throw new InvalidOperationException($"Wyvern's {part} reply was empty");
            }
            catch (JsonException ex)
            {
                LogUnusableReply($"{part}: invalid JSON, asking for a repair: {ex.Message}");
                var repaired = await _analyzerAgent.RepairJsonAsync(json, ex.Message, cancellationToken);
                try
                {
                    return JsonSerializer.Deserialize<T>(repaired, _jsonOptions)
                        ?? throw new InvalidOperationException($"Wyvern's {part} reply was empty");
                }
                catch (JsonException again)
                {
                    throw new InvalidOperationException($"Failed to parse Wyvern's {part} JSON: {again.Message}");
                }
            }
        }

        /// <summary>
        /// The questions a reply may put to a person: each one that passes <c>ask_human</c>'s checks, up to
        /// <see cref="WyvernAnalysis.MaxQuestions"/> (TASK-170). One that fails a check is dropped and logged.
        /// </summary>
        private List<WyvernQuestion> Askable(List<WyvernQuestion>? questions)
        {
            var askable = new List<WyvernQuestion>();
            foreach (var q in questions ?? new List<WyvernQuestion>())
            {
                var options = (q.Options ?? new List<string>()).Select(o => o.Trim()).Where(o => o.Length > 0).ToList();
                var allowFreeText = q.AllowFreeText ?? options.Count == 0;
                var text = q.Question?.Trim();
                if (AskHumanTool.Problem(text, options.ToArray(), allowFreeText, q.Context?.Trim(), q.Recommended?.Trim(),
                        q.RecommendedBecause?.Trim(), out var recommended) is { } problem)
                {
                    _logger?.LogWarning("Wyvern question dropped ({Problem}): {Question}", problem, text);
                    continue;
                }
                askable.Add(new WyvernQuestion
                {
                    Question = text!, Options = options, AllowFreeText = allowFreeText, Context = q.Context?.Trim(),
                    Recommended = recommended, RecommendedBecause = q.RecommendedBecause?.Trim()
                });
                if (askable.Count == WyvernAnalysis.MaxQuestions)
                    break;
            }
            return askable;
        }

        private void LogUnusableReply(string reason)
        {
            var raw = _analyzerAgent.LastRawResponse ?? string.Empty;
            _logger?.LogWarning(
                "Wyvern reply unusable for {SpecificationPath} ({Reason}). Raw reply, {Length} chars: {Excerpt}",
                _specificationPath, reason, raw.Length, raw.Length > 2000 ? raw[..2000] + "…" : raw);
        }

        /// <summary>
        /// Creates task files for each area containing individual tasks from the analysis.
        /// Can optionally process only specific areas (for reprocessing pending areas).
        /// </summary>
        /// <param name="areasToProcess">Optional list of area names to process. If null, processes all areas.</param>
        /// <param name="existingTaskFiles">Optional existing task files dictionary to merge with.</param>
        /// <returns>Dictionary of area names to task file paths, and list of areas that failed processing.</returns>
        public async Task<(Dictionary<string, string> TaskFiles, List<string> FailedAreas)> CreateTasksAsync(
            List<string>? areasToProcess = null,
            Dictionary<string, string>? existingTaskFiles = null)
        {
            if (_analysis == null)
            {
                throw new InvalidOperationException("Must call AnalyzeProjectAsync() first");
            }

            // Area names are matched case-insensitively ("CLI" from an earlier run and "cli" now are one file)
            var taskFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (existingArea, existingPath) in existingTaskFiles ?? new Dictionary<string, string>())
                taskFiles[existingArea] = existingPath;
            var failedAreas = new List<string>();

            // Determine which areas to process
            var areas = areasToProcess != null
                ? _analysis.Areas.Where(a => areasToProcess.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).ToList()
                : _analysis.Areas;

            _areasWithoutNewTasks.Clear();

            // A re-analysis re-plans against everything already written, in every area: a task whose id exists anywhere is that
            // task (SettleTaskIds gave every other one an id of its own)
            var existingTaskIds = LoadExistingTaskSummaries(_outputPath).Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var area in areas)
            {
                try
                {
                    // Simplified naming: {area}-tasks.md (project folder provides context)
                    // Sanitize area name: replace spaces and special characters (/, \, :, etc.) with dashes
                    var sanitizedAreaName = System.Text.RegularExpressions.Regex.Replace(
                        area.Name.ToLower(),
                        @"[\s/\\:*?""<>|]+",
                        "-"
                    );
                    // Remove leading/trailing dashes and collapse multiple dashes
                    sanitizedAreaName = System.Text.RegularExpressions.Regex.Replace(
                        sanitizedAreaName.Trim('-'),
                        @"-+",
                        "-"
                    );

                    // Ensure task subdirectory exists
                    var taskDir = Path.Combine(_outputPath, "tasks");
                    if (!Directory.Exists(taskDir))
                    {
                        Directory.CreateDirectory(taskDir);
                    }

                    var areaOutputPath = Path.Combine(taskDir, $"{sanitizedAreaName}-tasks.md");

                    // Load existing tracker if file exists to preserve task statuses
                    var tracker = new TaskTracker();
                    var areaFileExists = File.Exists(areaOutputPath);
                    if (areaFileExists)
                    {
                        tracker.LoadFromFile(areaOutputPath);
                    }

                    var added = 0;
                    foreach (var task in area.Tasks.OrderBy(t => t.DependencyLevel))
                    {
                        // Skip tasks that already exist - preserve their current status
                        if (existingTaskIds.Contains(task.Id))
                        {
                            _logger?.LogInformation("Task [{TaskId}] {Name} of {ProjectName} is written already; left as it is", task.Id, task.Name, _projectName);
                            continue;
                        }
                        existingTaskIds.Add(task.Id);
                        added++;

                        // The title line; the description rides beside it (TASK-268: it was dropped in Feb 2026)
                        var deps = task.Dependencies.Any()
                            ? $" (depends on: {string.Join(", ", task.Dependencies)})"
                            : "";
                        var taskDescription = $"[{task.Id}] {task.Name}{deps}";

                        // Parse priority from string to enum
                        var priority = ParsePriority(task.Priority);
                        var taskRecord = tracker.AddTask(taskDescription, priority, featureId: task.FeatureId);
                        taskRecord.Description = task.Description ?? "";

                        // Capture specification version for drift detection
                        if (_specification != null)
                        {
                            taskRecord.SpecificationVersion = _specification.Version;
                            taskRecord.SpecificationContentHash = _specification.ContentHash;
                        }

                        // Set the recommended agent type if available (normalized to valid agent type)
                        if (!string.IsNullOrEmpty(task.AgentType))
                        {
                            var normalizedAgentType = AgentTypeValidator.Normalize(task.AgentType);
                            tracker.UpdateTask(taskRecord, TaskStatus.Unassigned, normalizedAgentType);
                        }
                    }

                    // An area whose tasks all exist already adds no new file — it is done, not pending. Its file, if it has
                    // one, is left as it is: a Drake may be writing it, and an older copy would go over that (TASK-354)
                    if (added == 0)
                    {
                        if (areaFileExists)
                            taskFiles[area.Name] = areaOutputPath;
                        else
                            _areasWithoutNewTasks.Add(area.Name);
                        continue;
                    }

                    // Save the tracker with all individual tasks
                    tracker.SaveToFile(areaOutputPath, $"KoboldLair {area.Name} Tasks");

                    // Attached only now, so rows are written once with their final agent type and spec version.
                    if (TaskRepository != null && !string.IsNullOrEmpty(ProjectId))
                    {
                        tracker.Repository = TaskRepository;
                        tracker.Logger = _logger;
                        tracker.ProjectId = ProjectId;
                        tracker.AreaName = sanitizedAreaName;
                        try
                        {
                            await tracker.EnsureInRepositoryAsync();
                        }
                        catch (Exception dbEx)
                        {
                            // The task file is the source of truth here; a database failure must not fail the area.
                            _logger?.LogError(dbEx, "Failed to write tasks of area {Area} to the database", area.Name);
                        }
                    }

                    taskFiles[area.Name] = areaOutputPath;
                }
                catch (Exception ex)
                {
                    // Track failed areas for reprocessing with error details
                    System.Diagnostics.Debug.WriteLine($"Failed to create task file for area '{area.Name}': {ex.Message}");
                    failedAreas.Add(area.Name);
                }
            }

            return (taskFiles, failedAreas);
        }

        /// <summary>
        /// Gets the list of all area names from the analysis
        /// </summary>
        public List<string> GetAllAreaNames()
        {
            return _analysis?.Areas.Select(a => a.Name).ToList() ?? new List<string>();
        }

        private string CreateOrchestratorInput(WorkArea area)
        {
            var taskDescriptions = area.Tasks
                .OrderBy(t => t.DependencyLevel)
                .Select(t =>
                {
                    var deps = t.Dependencies.Any() ? $" (depends on: {string.Join(", ", t.Dependencies)})" : "";
                    return $"- [{t.Id}] {t.Name}{deps}: {t.Description}";
                });

            return $"I need help organizing work for the {area.Name} area.\n\nTasks:\n{string.Join("\n", taskDescriptions)}";
        }

        public string GenerateReport()
        {
            if (_analysis == null) return "No analysis available.";

            var report = new System.Text.StringBuilder();
            report.AppendLine($"# Wyvern Analysis: {_analysis.ProjectName}");
            report.AppendLine($"Total Tasks: {_analysis.TotalTasks}");

            foreach (var area in _analysis.Areas)
            {
                report.AppendLine($"\n## {area.Name}");
                foreach (var task in area.Tasks.OrderBy(t => t.DependencyLevel))
                {
                    report.AppendLine($"- [{task.Id}] {task.Name} (Level {task.DependencyLevel})");
                }
            }

            return report.ToString();
        }

        /// <summary>
        /// Gets the current analysis. Attempts to load from disk if not in memory.
        /// </summary>
        public WyvernAnalysis? Analysis
        {
            get
            {
                if (_analysis == null)
                {
                    TryLoadAnalysis();
                }
                return _analysis;
            }
        }

        /// <summary>
        /// Gets the path to the persisted analysis JSON file
        /// </summary>
        public string AnalysisPath => AnalysisJsonPath;

        /// <summary>
        /// Parses priority string from WyvernTask to TaskPriority enum
        /// </summary>
        private static TaskPriority ParsePriority(string priority)
        {
            return priority?.ToLower() switch
            {
                "critical" => TaskPriority.Critical,
                "high" => TaskPriority.High,
                "low" => TaskPriority.Low,
                _ => TaskPriority.Normal
            };
        }

        /// <summary>
        /// Validates task dependencies exist and removes invalid ones.
        /// Logs warnings for tasks with non-existent dependencies.
        /// </summary>
        private void ValidateAndFixTaskDependencies(WyvernAnalysis analysis)
        {
            // Build a set of all valid task IDs across all areas — plus tasks already written by an earlier analysis,
            // which a re-analysis's new tasks may depend on without re-emitting them
            var validTaskIds = new HashSet<string>(
                LoadExistingTaskSummaries(_outputPath).Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var area in analysis.Areas)
            {
                foreach (var task in area.Tasks)
                {
                    validTaskIds.Add(task.Id);
                }
            }

            // Check each task's dependencies - remove invalid ones
            foreach (var area in analysis.Areas)
            {
                foreach (var task in area.Tasks)
                {
                    if (task.Dependencies.Count == 0)
                        continue;

                    var invalidDeps = new List<string>();
                    foreach (var dep in task.Dependencies)
                    {
                        if (!validTaskIds.Contains(dep))
                        {
                            invalidDeps.Add(dep);
                        }
                    }

                    if (invalidDeps.Count > 0)
                    {
                        _logger?.LogWarning(
                            "Task [{TaskId}] has invalid dependencies: {InvalidDeps}. These will be removed.",
                            task.Id,
                            string.Join(", ", invalidDeps));

                        // Remove invalid dependencies
                        task.Dependencies.RemoveAll(d => invalidDeps.Contains(d, StringComparer.OrdinalIgnoreCase));
                    }
                }
            }

            // Detect and break circular dependencies
            DetectAndBreakCycles(analysis);
        }

        /// <summary>
        /// Detects circular dependencies between tasks and breaks them by removing the
        /// dependency edge that creates the cycle (from the task with higher dependency level).
        /// Uses depth-first search with coloring to detect back-edges.
        /// </summary>
        private void DetectAndBreakCycles(WyvernAnalysis analysis)
        {
            // Build adjacency map: taskId → list of dependency taskIds
            var allTasks = new Dictionary<string, WyvernTask>(StringComparer.OrdinalIgnoreCase);
            foreach (var area in analysis.Areas)
            {
                foreach (var task in area.Tasks)
                {
                    allTasks[task.Id] = task;
                }
            }

            // DFS cycle detection with coloring: White=unvisited, Gray=in-stack, Black=done
            var color = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=white, 1=gray, 2=black
            var cycleEdges = new List<(string From, string To)>();

            foreach (var taskId in allTasks.Keys)
                color[taskId] = 0;

            foreach (var taskId in allTasks.Keys)
            {
                if (color[taskId] == 0)
                    DfsCycleDetect(taskId, allTasks, color, cycleEdges);
            }

            // Break detected cycles by removing the back-edge dependency
            foreach (var (from, to) in cycleEdges)
            {
                if (allTasks.TryGetValue(from, out var task))
                {
                    task.Dependencies.RemoveAll(d => d.Equals(to, StringComparison.OrdinalIgnoreCase));
                    _logger?.LogWarning(
                        "Circular dependency detected: [{From}] → [{To}]. Removed dependency to break cycle.",
                        from, to);
                }
            }
        }

        private void DfsCycleDetect(
            string taskId,
            Dictionary<string, WyvernTask> allTasks,
            Dictionary<string, int> color,
            List<(string From, string To)> cycleEdges)
        {
            color[taskId] = 1; // Gray - in stack

            if (allTasks.TryGetValue(taskId, out var task))
            {
                foreach (var dep in task.Dependencies.ToList())
                {
                    if (!color.ContainsKey(dep))
                        continue; // Unknown task, already cleaned up

                    if (color[dep] == 1)
                    {
                        // Back-edge found: dep is in our DFS stack → cycle
                        cycleEdges.Add((taskId, dep));
                    }
                    else if (color[dep] == 0)
                    {
                        DfsCycleDetect(dep, allTasks, color, cycleEdges);
                    }
                }
            }

            color[taskId] = 2; // Black - done
        }

        public string ProjectName => _projectName;
        public string SpecificationPath => _specificationPath;

        /// <summary>
        /// Proposes a refinement of a task that escalated TaskInfeasible, NeedsSplit or MissingDependency (TASK-257): a
        /// split, a dependency (an existing task of the area or a new one), a revision, a removal, or no change. It changes
        /// nothing itself; Drake applies the proposal. A model failure or an answer that cannot be applied comes back as
        /// no change with the reason in <see cref="WyvernRefinementResult.Problem"/>.
        /// </summary>
        /// <param name="taskText">The task's full text, its tag and dependency clause included.</param>
        /// <param name="areaTasks">The area's other tasks, one line each ("[tag] text — state").</param>
        public async Task<WyvernRefinementResult> RefineTaskAsync(
            string taskId,
            string area,
            EscalationAlert escalation,
            List<ReflectionEntry> reflections,
            string taskText,
            IReadOnlyList<string> areaTasks)
        {
            try
            {
                var prompt = new System.Text.StringBuilder();
                prompt.AppendLine("# Task Refinement Request");
                prompt.AppendLine();
                prompt.AppendLine($"A Kobold working on a task of area '{area}' escalated: {escalation.Type}.");
                prompt.AppendLine($"Its summary: {escalation.Summary}");
                prompt.AppendLine();
                prompt.AppendLine("## The task");
                prompt.AppendLine(taskText);
                prompt.AppendLine();

                if (reflections.Any())
                {
                    prompt.AppendLine("## The Kobold's last reflections");
                    foreach (var r in reflections.TakeLast(5))
                    {
                        prompt.AppendLine($"- progress={r.ProgressPercent}%, confidence={r.ConfidencePercent}%, decision={r.Decision}");
                        if (ReflectionBlockers.Meaningful(r.Blockers) is { } wyvernBlocker)
                            prompt.AppendLine($"  Blockers: {wyvernBlocker}");
                    }
                    prompt.AppendLine();
                }

                if (areaTasks.Count > 0)
                {
                    prompt.AppendLine("## The area's other tasks");
                    foreach (var line in areaTasks.Take(60))
                        prompt.AppendLine($"- {line}");
                    prompt.AppendLine();
                }

                if (File.Exists(_specificationPath))
                {
                    var specContent = await File.ReadAllTextAsync(_specificationPath);
                    if (!string.IsNullOrEmpty(specContent))
                    {
                        prompt.AppendLine("## Specification (excerpt)");
                        prompt.AppendLine(specContent.Length > 3000 ? specContent[..3000] + "\n..." : specContent);
                        prompt.AppendLine();
                    }
                }

                prompt.AppendLine("## Decide");
                prompt.AppendLine("Choose one action:");
                prompt.AppendLine("- split: the task is too large. The original keeps what is left once its parts are done (`remaining`); "
                    + $"2 to {WyvernRefinementResult.MaxSubtasks} `subtasks` run first, in order.");
                prompt.AppendLine("- add_dependency: the task needs work it does not own. Name an existing task above by its tag "
                    + "(`dependsOn`), or, when none covers it, describe a new task (`newDependency`).");
                prompt.AppendLine("- revise: the task cannot be done as written; `revised` is its new text, feasible within the specification.");
                prompt.AppendLine("- remove: the task should not be done at all.");
                prompt.AppendLine("- no_change: the Kobold can finish it as it is.");
                prompt.AppendLine("Write every task text like the task above: target files, what to implement, exports. "
                    + "Leave out tags and \"(depends on: ...)\" clauses; they are added for you.");
                prompt.AppendLine();
                prompt.AppendLine(LookUpFirst);
                prompt.AppendLine("Return ONLY this JSON object (omit the fields your action does not use):");
                prompt.AppendLine("{ \"action\": \"split|add_dependency|revise|remove|no_change\", \"reason\": \"one sentence for the Kobold\",");
                prompt.AppendLine("  \"remaining\": \"...\", \"subtasks\": [ { \"title\": \"...\", \"description\": \"...\" } ],");
                prompt.AppendLine("  \"dependsOn\": \"tag\", \"newDependency\": { \"title\": \"...\", \"description\": \"...\" },");
                prompt.AppendLine("  \"revised\": \"...\" }");

                // Over the overseer's turns: a lookup first, then the JSON (TASK-264; one turn ended on the lookup)
                var reply = await _analyzerAgent.ConsultAsync(prompt.ToString());
                var result = WyvernRefinementResult.Parse(reply);
                if (result.Problem != null)
                    _logger?.LogWarning("Wyvern's refinement answer for task {TaskId} was not usable; it began: {Reply}", taskId, Start(reply));

                _logger?.LogInformation(
                    "Wyvern refinement for task {TaskId}: {Action} - {Reason}{Problem}",
                    taskId, result.Action, result.Reason, result.Problem == null ? "" : $" (not usable: {result.Problem})");
                return result;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error during Wyvern refinement for task {TaskId}", taskId);
                return WyvernRefinementResult.Unusable($"the refinement failed: {ex.Message}");
            }
        }

        /// <summary>What both questions tell Wyvern about its read-only tools (TASK-264).</summary>
        private const string LookUpFirst =
            "You may look things up first with your read-only tools (the workspace, the task lists, the specification); "
            + "your last message is the JSON, and nothing else.";

        /// <summary>The start of a reply for a log line: enough to see what came back, never a whole file.</summary>
        internal static string Start(string? reply) =>
            string.IsNullOrWhiteSpace(reply) ? "(nothing: the turns ended on a lookup)"
            : reply.Length <= 400 ? reply : reply[..400] + "…";

        /// <summary>
        /// Picks the agent type that should take a task whose agent escalated that it was the wrong type (TASK-258), from
        /// the valid types other than <paramref name="tried"/>. Null when the model fails or names no such type.
        /// </summary>
        public async Task<(string AgentType, string Reason)?> ChooseAgentTypeAsync(string taskText, string blocker,
            IReadOnlyCollection<string> tried)
        {
            try
            {
                var prompt = new System.Text.StringBuilder();
                prompt.AppendLine("# Choose an agent type");
                prompt.AppendLine();
                prompt.AppendLine($"An agent of type {string.Join(", then ", tried)} worked on this task and escalated that it is "
                    + "the wrong type of agent for it.");
                prompt.AppendLine($"Its reason: {blocker}");
                prompt.AppendLine();
                prompt.AppendLine("## The task");
                prompt.AppendLine(taskText);
                prompt.AppendLine();
                prompt.AppendLine(AgentTypeGuide.Text(exclude: tried)); // the tried types are left out of its list (TASK-328)
                prompt.AppendLine();
                prompt.AppendLine($"Already tried, never choose: {string.Join(", ", tried)}");
                prompt.AppendLine();
                prompt.AppendLine(LookUpFirst);
                prompt.AppendLine("Return ONLY this JSON object: { \"agentType\": \"one valid type\", \"reason\": \"one sentence\" }");

                // Over the overseer's turns, as the refinement (TASK-264)
                var reply = await _analyzerAgent.ConsultAsync(prompt.ToString());
                using var doc = JsonDocument.Parse(OrchestratorAgent.ExtractJson(reply ?? ""));
                var type = doc.RootElement.TryGetProperty("agentType", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var reason = doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                if (!AgentTypeValidator.IsValid(type))
                {
                    _logger?.LogWarning("Wyvern named no valid agent type for a reassignment: {Reply}", reply);
                    return null;
                }
                var normalized = AgentTypeValidator.Normalize(type);
                if (tried.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    _logger?.LogWarning("Wyvern chose {Type} for a reassignment, which was already tried", normalized);
                    return null;
                }
                return (normalized, reason ?? "chosen by Wyvern");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Wyvern could not choose an agent type for a reassignment");
                return null;
            }
        }
    }
}
