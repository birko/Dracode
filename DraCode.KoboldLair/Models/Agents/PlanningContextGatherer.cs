using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Agents
{
    /// <summary>What a task's planner is given about its workspace and what was learned before (TASK-334).</summary>
    internal sealed record PlanningContext(
        List<string>? WorkspaceFiles,
        HashSet<string>? FilesInUse,
        Dictionary<string, string>? FileMetadata,
        List<KoboldImplementationPlan>? RelatedPlans,
        List<PlanningInsight>? SimilarTaskInsights,
        Dictionary<string, string>? BestPractices,
        Dictionary<string, List<string>>? ModuleApis);

    /// <summary>
    /// Gathers what a task's planner is given (TASK-334, CR-43): the workspace's files, the files other Kobolds are working
    /// on and what each is for, related plans, insights from similar tasks (other projects' when this one has few), best
    /// practices for the agent type, and the public API signatures of the workspace's modules merged with other feature
    /// branches'. Moved out of <c>Kobold.EnsurePlanAsync</c>, which asks the planner with it. A part that cannot be read
    /// is left out and planning goes on without it.
    /// </summary>
    internal sealed class PlanningContextGatherer
    {
        private readonly string _workspacePath;
        private readonly string _projectId;
        private readonly string _taskId;
        private readonly string _agentType;
        private readonly SharedPlanningContextService? _shared;
        private readonly SharedPlanningContextService? _crossBranch;
        private readonly ILogger? _logger;

        /// <param name="shared">The planning context Drake passed for this plan: files in use, related plans, insights.</param>
        /// <param name="crossBranch">The Kobold's own planning context, whose module exports other branches registered.</param>
        internal PlanningContextGatherer(string workspacePath, string projectId, string taskId, string agentType,
            SharedPlanningContextService? shared, SharedPlanningContextService? crossBranch, ILogger? logger = null)
        {
            _workspacePath = workspacePath;
            _projectId = projectId;
            _taskId = taskId;
            _agentType = agentType;
            _shared = shared;
            _crossBranch = crossBranch;
            _logger = logger;
        }

        internal async Task<PlanningContext> GatherAsync()
        {
            List<string>? workspaceFiles = null;
            HashSet<string>? filesInUse = null;
            Dictionary<string, string>? fileMetadata = null;
            List<KoboldImplementationPlan>? relatedPlans = null;
            List<PlanningInsight>? similarTaskInsights = null;
            Dictionary<string, string>? bestPractices = null;

            try
            {
                if (Directory.Exists(_workspacePath))
                    workspaceFiles = FirstPromptBudget.ListWorkspace(_workspacePath);

                if (_shared != null && !string.IsNullOrEmpty(_projectId))
                {
                    filesInUse = await _shared.GetFilesInUseAsync(_projectId, _taskId);

                    var metadataDict = await _shared.GetFileMetadataAsync(_projectId);
                    fileMetadata = metadataDict.ToDictionary(
                        kvp => kvp.Key,
                        kvp => string.IsNullOrWhiteSpace(kvp.Value.Purpose)
                            ? $"{kvp.Value.Category} file"
                            : kvp.Value.Purpose);

                    // Plans that touched the same files
                    if (workspaceFiles != null && workspaceFiles.Any())
                    {
                        relatedPlans = await _shared.GetRelatedPlansAsync(_projectId, _taskId, workspaceFiles);
                        if (relatedPlans.Any())
                            _logger?.LogDebug("Found {Count} related plans for task {TaskId}",
                                relatedPlans.Count, _taskId[..Math.Min(8, _taskId.Length)]);
                    }

                    // Insights from similar task executions (same agent type), other projects' when there are few
                    similarTaskInsights = await _shared.GetSimilarTaskInsightsAsync(_projectId, _agentType);
                    if (similarTaskInsights.Any())
                        _logger?.LogDebug("Found {Count} similar task insights for agent type {AgentType}",
                            similarTaskInsights.Count, _agentType);

                    bestPractices = await _shared.GetBestPracticesAsync(_agentType);

                    if (similarTaskInsights.Count < 3)
                    {
                        var crossProjectInsights = await _shared.GetCrossProjectInsightsAsync(_projectId, _agentType);
                        if (crossProjectInsights.Any())
                        {
                            _logger?.LogDebug("Added {Count} cross-project insights for agent type {AgentType}",
                                crossProjectInsights.Count, _agentType);
                            similarTaskInsights.AddRange(crossProjectInsights);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to gather workspace state for planning, proceeding without it");
            }

            return new PlanningContext(workspaceFiles, filesInUse, fileMetadata, relatedPlans, similarTaskInsights,
                bestPractices, await ModuleApisAsync());
        }

        /// <summary>
        /// The workspace's module APIs, merged with those other feature branches registered: the workspace's own win,
        /// as it has the freshest copy.
        /// </summary>
        private async Task<Dictionary<string, List<string>>?> ModuleApisAsync()
        {
            Dictionary<string, List<string>>? moduleApis = null;
            try
            {
                if (Directory.Exists(_workspacePath))
                    moduleApis = ExtractModuleApis(_workspacePath);

                if (_crossBranch != null && !string.IsNullOrEmpty(_projectId))
                {
                    var crossBranchApis = await _crossBranch.GetAllModuleExportsAsync(_projectId);
                    if (crossBranchApis.Count > 0)
                    {
                        moduleApis ??= new Dictionary<string, List<string>>();
                        foreach (var (filePath, signatures) in crossBranchApis)
                            moduleApis.TryAdd(filePath, signatures);
                        _logger?.LogDebug("Merged {Count} cross-branch API files into planning context", crossBranchApis.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Could not extract module APIs for planning, proceeding without");
            }
            return moduleApis;
        }

        /// <summary>
        /// Public API signatures (exports, public classes, functions) of the workspace's source files, by path relative to
        /// it: at most 30 files and 20 signatures a file.
        /// </summary>
        internal static Dictionary<string, List<string>> ExtractModuleApis(string workspacePath)
        {
            var apis = new Dictionary<string, List<string>>();
            var extensions = new[] { ".ts", ".js", ".cs", ".py" };

            var files = Directory.GetFiles(workspacePath, "*.*", SearchOption.AllDirectories)
                .Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Where(f => IsModuleSource(Path.GetRelativePath(workspacePath, f).Replace('\\', '/')))
                .Take(30); // Limit to prevent excessive reading

            foreach (var file in files)
            {
                try
                {
                    var signatures = ExtractApiSignaturesFromContent(File.ReadAllText(file), Path.GetExtension(file).ToLowerInvariant());
                    if (signatures.Count > 0)
                        apis[Path.GetRelativePath(workspacePath, file).Replace('\\', '/')] = signatures;
                }
                catch
                {
                    // Skip files that can't be read
                }
            }

            return apis;
        }

        /// <summary>
        /// Whether a file, by its path relative to the workspace, is module source whose API the planner is given (TASK-336):
        /// not inside an ignored folder (<see cref="FirstPromptBudget.IgnoredDirectories"/>: <c>.git</c>, <c>node_modules</c>,
        /// <c>bin</c>, <c>obj</c>, <c>.vs</c>) or a test folder, and not a test file by its language's naming. Whole folder
        /// and file names are matched, never substrings of the full path: that dropped every file of a workspace under a
        /// folder whose name held "test", "bin" or "obj" (<c>contest-app</c>, <c>latest</c>, <c>cabinet</c>, <c>objects</c>),
        /// and files such as <c>contest.ts</c> or <c>subject.cs</c>.
        /// </summary>
        internal static bool IsModuleSource(string relativePath)
        {
            var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;
            foreach (var folder in parts[..^1])
            {
                if (FirstPromptBudget.IgnoredDirectories.Contains(folder, StringComparer.OrdinalIgnoreCase) || IsTestFolder(folder))
                    return false;
            }
            return !IsTestFile(parts[^1]);
        }

        private static bool IsTestFolder(string folder) =>
            folder.ToLowerInvariant() is "test" or "tests" or "__tests__" or "spec" or "specs"
            || folder.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || folder.EndsWith(".Test", StringComparison.OrdinalIgnoreCase);

        // *.test.ts / *.spec.js, test_x.py / x_test.py, StoreTests.cs / StoreTest.cs (PascalCase: Contest.cs is no test)
        private static bool IsTestFile(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower.Contains(".test.") || lower.Contains(".spec.")
                || (lower.EndsWith(".py") && (lower.StartsWith("test_") || lower.EndsWith("_test.py")))
                || name.EndsWith("Tests.cs", StringComparison.Ordinal) || name.EndsWith("Test.cs", StringComparison.Ordinal);
        }

        /// <summary>
        /// API signatures of one file's content, at most 20: TypeScript/JavaScript exports, C# public types and members,
        /// Python top-level definitions not starting with an underscore. Also registers a finished step's exports for
        /// other branches (<c>UpdatePlanStepTool</c>).
        /// </summary>
        internal static List<string> ExtractApiSignaturesFromContent(string content, string ext)
        {
            var signatures = new List<string>();
            foreach (var line in content.Split('\n'))
            {
                var trimmed = line.Trim();
                if (ext is ".ts" or ".js")
                {
                    if (trimmed.StartsWith("export ") || trimmed.StartsWith("export{"))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
                else if (ext == ".cs")
                {
                    if (trimmed.StartsWith("public ") && (trimmed.Contains("class ") || trimmed.Contains("interface ") || trimmed.Contains("(") || trimmed.Contains("enum ")))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
                else if (ext == ".py")
                {
                    if ((trimmed.StartsWith("def ") || trimmed.StartsWith("class ")) && !trimmed.StartsWith("def _"))
                        signatures.Add(trimmed.Length > 120 ? trimmed[..120] + "..." : trimmed);
                }
            }
            return signatures.Take(20).ToList();
        }
    }
}
