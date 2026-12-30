using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Factories;
using System.Text.Json;

namespace DraCode.KoboldLair.Server.Services
{
    public class WyrmProcessingService : PeriodicBackgroundService
    {
        private readonly ILogger<WyrmProcessingService> _logger;
        private readonly ProjectService _projectService;
        private readonly WyrmFactory _wyrmFactory;
        private readonly SharedPlanningContextService? _sharedPlanningContext;
        private readonly SemaphoreSlim _projectThrottle;
        private const int MaxConcurrentProjects = 5;

        /// <summary>
        /// Pre-analyses in a row that may fail for a reason other than a failed model call before the project goes to
        /// Failed (TASK-319). Each failed one was retried every cycle without end, a model call or two a minute.
        /// </summary>
        public const int MaxUnusablePreAnalyses = 3;

        // Each project's failed pre-analyses in a row, failed model calls not counted; a restart starts afresh (TASK-319)
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _unusableInARow = new();

        protected override ILogger Logger => _logger;

        public WyrmProcessingService(
            ILogger<WyrmProcessingService> logger,
            ProjectService projectService,
            WyrmFactory wyrmFactory,
            SharedPlanningContextService? sharedPlanningContext = null,
            int checkIntervalSeconds = 60)
            : base(TimeSpan.FromSeconds(checkIntervalSeconds))
        {
            _logger = logger;
            _projectService = projectService;
            _wyrmFactory = wyrmFactory;
            _sharedPlanningContext = sharedPlanningContext;
            _projectThrottle = new SemaphoreSlim(MaxConcurrentProjects, MaxConcurrentProjects);
        }

        protected override async Task ExecuteCycleAsync(CancellationToken stoppingToken)
        {
            var projects = _projectService.GetProjectsByStatus(ProjectStatus.New)
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .ToList();

            if (!projects.Any()) return;

            var skipped = _projectService.GetProjectsByStatus(ProjectStatus.New)
                .Where(p => p.ExecutionState != ProjectExecutionState.Running)
                .ToList();
            foreach (var p in skipped)
            {
                _logger.LogDebug("Skipping project {ProjectName} - execution state: {State}", p.Name, p.ExecutionState);
            }

            // Each project's pre-analysis goes on past this cycle (TASK-322): one slow model call no longer holds up another
            // project's, and a project still being pre-analysed is not started again
            foreach (var project in projects)
                if (!_projectService.IsAgentEnabled(project.Id, "wyrm"))
                    PassToWyvern(project);
                else if (!ProjectWork.TryStart(project.Id, () => RunWyrmAsync(project, stoppingToken)))
                    _logger.LogDebug("[Wyrm] {ProjectName} is still being pre-analysed", project.Name);
        }

        /// <summary>
        /// A project with its Wyrm switched off goes to its analysis with no pre-analysis made (TASK-377); one from before the
        /// switch, if there is one, is still read.
        /// </summary>
        private void PassToWyvern(Project project)
        {
            _unusableInARow.TryRemove(project.Id, out _);
            RecordError(project.Id, null);
            _projectService.UpdateProjectStatus(project.Id, ProjectStatus.WyrmAssigned);
            _logger.LogInformation("[Wyrm] {ProjectName} goes to its analysis without a pre-analysis: Wyrm is disabled", project.Name);
        }

        /// <summary>Makes the project's pre-analysis agent; a test gives its own.</summary>
        protected virtual WyrmPreAnalysisAgent CreateAgent(Project project) => _wyrmFactory.CreateWyrmPreAnalysisAgent(project);

        private async Task RunWyrmAsync(Project project, CancellationToken stoppingToken)
        {
            await _projectThrottle.WaitAsync(stoppingToken);
            try
            {
                _logger.LogInformation("[Wyrm] START {ProjectName} | Starting pre-analysis", project.Name);

                var wyrmStart = DateTime.UtcNow;

                var wyrmAgent = CreateAgent(project);
                var spec = File.Exists(project.Paths.Specification)
                    ? await File.ReadAllTextAsync(project.Paths.Specification, stoppingToken)
                    : "";

                // Checked before the model call: Wyrm never works from a features file that does not parse (TASK-343)
                SpecificationService.EnsureReadable(Path.GetDirectoryName(project.Paths.Specification));

                // Include features context so Wyrm can factor feature priorities into its analysis
                var specFolder = Path.GetDirectoryName(project.Paths.Specification) ?? "";
                var featuresPath = Path.Combine(specFolder, "specification.features.json");
                if (File.Exists(featuresPath))
                {
                    try
                    {
                        var featuresJson = await File.ReadAllTextAsync(featuresPath, stoppingToken);
                        using var doc = JsonDocument.Parse(featuresJson);
                        if (doc.RootElement.TryGetProperty("features", out var featuresArray))
                        {
                            var featureLines = new List<string>();
                            foreach (var feature in featuresArray.EnumerateArray())
                            {
                                var name = feature.TryGetProperty("name", out var n) ? n.GetString() : null;
                                var priority = feature.TryGetProperty("priority", out var p) ? p.GetString() : null;
                                var description = feature.TryGetProperty("description", out var d) ? d.GetString() : null;
                                var status = feature.TryGetProperty("status", out var s) ? s.GetString() : null;
                                if (!string.IsNullOrEmpty(name) && status is "Ready" or "Draft")
                                {
                                    featureLines.Add($"- **{name}** (Priority: {priority ?? "Normal"}): {description ?? ""}");
                                }
                            }
                            if (featureLines.Any())
                            {
                                spec += "\n\n## Defined Features:\n\n" + string.Join("\n", featureLines);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not load features for Wyrm analysis of {ProjectName}", project.Name);
                    }
                }

                // GAP 2 FIX: Build cross-project insights context
                var crossProjectContext = await BuildCrossProjectContextAsync(project.Id);

                // The project's lasting records, for Wyrm to update, when the project uses the lifecycle layer (TASK-215, TASK-211)
                var recordsSection = project.LifecycleEnabled
                    ? ProjectConventions.PromptSection(await ProjectConventions.LoadAsync(project.Paths.Output))
                    : null;

                // An unusable pre-analysis (an empty reply, JSON that will not parse after one repair, no summary, a
                // failed model call) throws, and the project stays New for the next cycle: no default recommendation, which
                // carries no constraints, takes Wyrm's place (TASK-299)
                var rec = await wyrmAgent.RecommendAsync(spec, crossProjectContext, recordsSection, stoppingToken);
                rec.ProjectId = project.Id;
                rec.ProjectName = project.Name;
                if (project.LifecycleEnabled &&
                    await ProjectConventions.ApplyAsync(project.Paths.Output, spec, rec, DateTime.UtcNow) is { } records)
                    _logger.LogInformation("[Wyrm] {ProjectName}: {Active} active project record(s), {Retired} retired",
                        project.Name, records.Entries.Count(e => e.Status == ProjectConventions.Active),
                        records.Entries.Count(e => e.Status == ProjectConventions.Retired));
                else
                {
                    rec.Records = null; // a project without the layer keeps no records (TASK-211)
                    rec.RetiredRecords = null;
                }

                // The guide's conventions block follows Wyrm's records (TASK-213)
                if (project.LifecycleEnabled)
                    await _projectService.RefreshLifecycleLayerAsync(project);

                var path = Path.Combine(project.Paths.Output, "wyrm-recommendation.json");
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(rec, new JsonSerializerOptions {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                }), stoppingToken);

                var wyrmDuration = DateTime.UtcNow - wyrmStart;

                _unusableInARow.TryRemove(project.Id, out _);
                RecordError(project.Id, null);
                _projectService.UpdateProjectStatus(project.Id, ProjectStatus.WyrmAssigned);
                _logger.LogInformation("[Wyrm] COMPLETE {ProjectName} | Duration: {Duration}ms", project.Name, wyrmDuration.TotalMilliseconds.ToString("F0"));

                // Warn if Wyrm took too long
                if (wyrmDuration.TotalSeconds > 60)
                {
                    _logger.LogWarning("[Wyrm] SLOW {ProjectName} | Pre-analysis took {Duration}s",
                        project.Name, wyrmDuration.TotalSeconds.ToString("F1"));
                }
            }
            catch (ModelCallFailedException ex)
            {
                // No reply to judge (an outage, a rate limit): retried next cycle, and not counted (TASK-319)
                _logger.LogWarning(ex, "[Wyrm] FAILED {ProjectName} | Its model call failed; the project stays New and is retried",
                    project.Name);
                if (!stoppingToken.IsCancellationRequested)
                    RecordError(project.Id, $"Wyrm pre-analysis failed: {ex.Message}");
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var inARow = _unusableInARow.AddOrUpdate(project.Id, 1, (_, n) => n + 1);
                if (inARow >= MaxUnusablePreAnalyses)
                {
                    _unusableInARow.TryRemove(project.Id, out _);
                    _logger.LogError(ex, "[Wyrm] FAILED {ProjectName} | Pre-analysis failed {Count} times in a row; the project goes to Failed",
                        project.Name, inARow);
                    _projectService.UpdateProjectStatus(project.Id, ProjectStatus.Failed,
                        $"Wyrm pre-analysis failed {inARow} times in a row: {ex.Message} Change the specification or the " +
                        "provider, then retry the analysis (retry_analysis).");
                    return;
                }
                _logger.LogError(ex, "[Wyrm] FAILED {ProjectName} | Pre-analysis failed ({Count} of {Max} in a row); the project stays New and is retried",
                    project.Name, inARow, MaxUnusablePreAnalyses);
                RecordError(project.Id, $"Wyrm pre-analysis failed: {ex.Message}");
            }
            finally { _projectThrottle.Release(); }
        }

        /// <summary>Sets the project's error message on its stored copy, which the run may not hold any more.</summary>
        private void RecordError(string projectId, string? message)
        {
            var current = _projectService.GetProject(projectId);
            if (current == null || current.Tracking.ErrorMessage == message) return;
            current.Tracking.ErrorMessage = message;
            _projectService.UpdateProject(current);
        }


        /// <summary>
        /// Builds cross-project learning context for Wyrm analysis (GAP 2 FIX)
        /// </summary>
        private async Task<string> BuildCrossProjectContextAsync(string projectId)
        {
            if (_sharedPlanningContext == null)
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder();

            try
            {
                // Get insights from other successful projects
                var codingInsights = await _sharedPlanningContext.GetCrossProjectInsightsAsync(projectId, "coding", 5);
                var csharpInsights = await _sharedPlanningContext.GetCrossProjectInsightsAsync(projectId, "csharp", 3);
                var jsInsights = await _sharedPlanningContext.GetCrossProjectInsightsAsync(projectId, "javascript", 3);
                var pythonInsights = await _sharedPlanningContext.GetCrossProjectInsightsAsync(projectId, "python", 3);

                var allInsights = codingInsights
                    .Concat(csharpInsights)
                    .Concat(jsInsights)
                    .Concat(pythonInsights)
                    .GroupBy(i => i.AgentType)
                    .ToList();

                if (!allInsights.Any())
                {
                    return string.Empty;
                }

                sb.AppendLine();
                sb.AppendLine("## Cross-Project Learning Context");
                sb.AppendLine();
                sb.AppendLine("Based on previous successful projects, here are patterns to consider:");
                sb.AppendLine();

                foreach (var group in allInsights)
                {
                    var agentType = group.Key;
                    var insights = group.ToList();
                    var avgSteps = insights.Average(i => i.StepCount);
                    var avgDuration = insights.Average(i => i.DurationSeconds);
                    var successRate = insights.Count(i => i.Success) / (double)insights.Count * 100;

                    sb.AppendLine($"**{agentType} tasks**: {insights.Count} completed, avg {avgSteps:F1} steps, {avgDuration:F0}s duration, {successRate:F0}% success rate");
                }

                sb.AppendLine();
                sb.AppendLine("Consider these patterns when recommending agent types and estimating complexity.");
                sb.AppendLine();

                _logger.LogDebug("Added cross-project context with {Count} insight groups for project {Name}",
                    allInsights.Count, projectId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to build cross-project context, proceeding without it");
            }

            return sb.ToString();
        }

    }
}
