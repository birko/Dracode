using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Background service that monitors for new project specifications and processes them with Wyverns.
    /// Runs every minute to check for projects needing processing.
    /// </summary>
    public class WyvernProcessingService : PeriodicBackgroundService
    {
        private readonly ILogger<WyvernProcessingService> _logger;
        private readonly ProjectService _projectService;

        // Throttle concurrent project processing to avoid overwhelming LLM providers
        private readonly SemaphoreSlim _projectThrottle;
        private const int MaxConcurrentProjects = 5;

        protected override ILogger Logger => _logger;

        public WyvernProcessingService(
            ILogger<WyvernProcessingService> logger,
            ProjectService projectService,
            int checkIntervalSeconds = 60)
            : base(TimeSpan.FromSeconds(checkIntervalSeconds))
        {
            _logger = logger;
            _projectService = projectService;
            _projectThrottle = new SemaphoreSlim(MaxConcurrentProjects, MaxConcurrentProjects);
        }

        /// <summary>
        /// Processes all projects by iterating through the project repository
        /// </summary>
        protected override async Task ExecuteCycleAsync(CancellationToken cancellationToken)
        {
            var allProjects = _projectService.GetAllProjects();
            if (allProjects.Count == 0)
            {
                _logger.LogDebug("No projects registered");
                return;
            }

            _logger.LogInformation("📋 Found {Count} project(s)", allProjects.Count);

            // Process projects that need analysis (WyrmAssigned status from WyrmProcessingService)
            var wyrmAssigned = _projectService.GetProjectsByStatus(ProjectStatus.WyrmAssigned);

            // Skip projects that are not in Running execution state
            var pausedProjects = wyrmAssigned.Where(p => p.ExecutionState != ProjectExecutionState.Running).ToList();
            foreach (var project in pausedProjects)
            {
                _logger.LogDebug("Skipping project {ProjectName} - execution state: {State}", project.Name, project.ExecutionState);
            }

            var projectsNeedingAnalysis = await WithoutOpenQuestionsAsync(wyrmAssigned
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .Where(p => _projectService.IsAgentEnabled(p.Id, "wyvern"))
                .ToList());

            var skippedAnalysis = wyrmAssigned
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .Where(p => !_projectService.IsAgentEnabled(p.Id, "wyvern"))
                .ToList();
            foreach (var project in skippedAnalysis)
            {
                _logger.LogInformation("⏭️ Skipping analysis for project {ProjectName} - Wyvern disabled", project.Name);
            }

            if (projectsNeedingAnalysis.Count > 0)
            {
                _logger.LogInformation("🔍 Analyzing {Count} project(s) (max {Max} concurrent)", projectsNeedingAnalysis.Count, MaxConcurrentProjects);
                // Each analysis goes on past this cycle (TASK-322): one slow analysis no longer holds up another project's
                foreach (var project in projectsNeedingAnalysis)
                    if (!ProjectWork.TryStart(project.Id, () => ThrottledAsync(project, AnalyzeProjectAsync, "analyze", cancellationToken)))
                        _logger.LogDebug("[Wyvern] {ProjectName} is still being analysed", project.Name);
            }

            // Process projects with modified specifications (in parallel)
            var modifiedSpecs = _projectService.GetProjectsByStatus(ProjectStatus.SpecificationModified);

            var pausedModified = modifiedSpecs.Where(p => p.ExecutionState != ProjectExecutionState.Running).ToList();
            foreach (var project in pausedModified)
            {
                _logger.LogDebug("Skipping reanalysis for {ProjectName} - execution state: {State}", project.Name, project.ExecutionState);
            }

            var projectsWithModifiedSpecs = modifiedSpecs
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .Where(p => _projectService.IsAgentEnabled(p.Id, "wyvern"))
                .ToList();

            var skippedReanalysis = modifiedSpecs
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .Where(p => !_projectService.IsAgentEnabled(p.Id, "wyvern"))
                .ToList();
            foreach (var project in skippedReanalysis)
            {
                _logger.LogInformation("⏭️ Skipping reanalysis for project {ProjectName} - Wyvern disabled", project.Name);
            }

            // A feature whose decisions the person has not made yet holds the re-analysis too (TASK-214)
            var awaitingDecisions = new List<Project>();
            foreach (var project in projectsWithModifiedSpecs)
                if (await _projectService.FeaturesAwaitDecisionsAsync(project.Id))
                {
                    _logger.LogDebug("Skipping reanalysis for {ProjectName} - a feature waits on the person's decisions", project.Name);
                    awaitingDecisions.Add(project);
                }
            projectsWithModifiedSpecs = projectsWithModifiedSpecs.Except(awaitingDecisions).ToList();

            if (projectsWithModifiedSpecs.Count > 0)
            {
                _logger.LogInformation("🔄 Reanalyzing {Count} modified project(s) (max {Max} concurrent)", projectsWithModifiedSpecs.Count, MaxConcurrentProjects);
                // A re-analysis no longer waits for this cycle's first analyses (TASK-322)
                foreach (var project in projectsWithModifiedSpecs)
                    if (!ProjectWork.TryStart(project.Id, () => ThrottledAsync(project, ReanalyzeModifiedProjectAsync, "reanalyze", cancellationToken)))
                        _logger.LogDebug("[Wyvern] {ProjectName} is still being analysed", project.Name);
            }

            // Detect stuck projects in intermediate states
            DetectStuckProjects(allProjects);

            // Log statistics
            var stats = _projectService.GetStatistics();
            _logger.LogInformation("📊 {Stats}", stats);
        }

        /// <summary>
        /// Detects projects stuck in intermediate states (WyrmAssigned, AwaitingVerification)
        /// for longer than the configured threshold and logs warnings.
        /// </summary>
        private void DetectStuckProjects(List<Project> allProjects)
        {
            var stuckThreshold = TimeSpan.FromHours(2);
            var now = DateTime.UtcNow;

            var stuckStatuses = new[] { ProjectStatus.WyrmAssigned, ProjectStatus.AwaitingVerification };

            foreach (var project in allProjects)
            {
                if (!stuckStatuses.Contains(project.Status) || project.ExecutionState != ProjectExecutionState.Running)
                    continue;

                var lastUpdate = project.Timestamps.UpdatedAt ?? project.Timestamps.CreatedAt ?? now;
                var stuckDuration = now - lastUpdate;

                if (stuckDuration > stuckThreshold)
                {
                    _logger.LogWarning(
                        "⚠️ Project '{ProjectName}' stuck in {Status} for {Hours:F1} hours. " +
                        "Last updated: {LastUpdate:yyyy-MM-dd HH:mm} UTC. " +
                        "Consider checking service health or retrying manually.",
                        project.Name,
                        project.Status,
                        stuckDuration.TotalHours,
                        lastUpdate);
                }
            }
        }

        /// <summary>One project's analysis or re-analysis, within the service's concurrency limit.</summary>
        private async Task ThrottledAsync(Project project, Func<Project, CancellationToken, Task> analyse, string what, CancellationToken cancellationToken)
        {
            await _projectThrottle.WaitAsync(cancellationToken);
            try
            {
                await analyse(project, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The server stops: the project keeps its status and is analysed after the restart (TASK-388)
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to {What} project: {ProjectId}", what, project.Id);
            }
            finally
            {
                _projectThrottle.Release();
            }
        }

        /// <summary>
        /// Runs Wyvern analysis on a project with timing
        /// </summary>
        protected virtual async Task AnalyzeProjectAsync(Project project, CancellationToken cancellationToken)
        {
            _logger.LogInformation("[Wyvern] START {ProjectName} | Beginning analysis", project.Name);

            var analysisStart = DateTime.UtcNow;
            var analysis = await _projectService.AnalyzeProjectAsync(project.Id, cancellationToken);
            var analysisDuration = DateTime.UtcNow - analysisStart;

            _logger.LogInformation("[Wyvern] COMPLETE {ProjectName} | Duration: {Duration}ms | Tasks: {TaskCount}",
                project.Name, analysisDuration.TotalMilliseconds.ToString("F0"), analysis.TotalTasks);

            // Warn if analysis took too long
            if (analysisDuration.TotalSeconds > 120)
            {
                _logger.LogWarning("[Wyvern] SLOW {ProjectName} | Analysis took {Duration}s",
                    project.Name, analysisDuration.TotalSeconds.ToString("F1"));
            }
        }

        /// <summary>
        /// Reanalyzes a project whose specification was modified.
        /// First transitions back to WyvernAssigned, then runs normal analysis.
        /// </summary>
        protected virtual async Task ReanalyzeModifiedProjectAsync(Project project, CancellationToken cancellationToken)
        {
            _logger.LogInformation("[Wyvern] REANALYZE {ProjectName} | Starting reanalysis", project.Name);

            var reanalysisStart = DateTime.UtcNow;

            // With the lifecycle layer, Wyrm refreshes its lasting records first; Wyvern analyses after it (TASK-240)
            if (_projectService.RouteChangedSpecificationThroughWyrm(project.Id))
                return;

            // Transition back to WyvernAssigned so normal analysis flow can pick it up
            // This allows Wyvern to re-analyze with potentially updated Wyrm recommendations
            _projectService.UpdateProjectStatus(project.Id, ProjectStatus.WyrmAssigned);

            // Run analysis (which will create new tasks for changes)
            var analysis = await _projectService.AnalyzeProjectAsync(project.Id, cancellationToken);
            var reanalysisDuration = DateTime.UtcNow - reanalysisStart;

            _logger.LogInformation("[Wyvern] REANALYZE COMPLETE {ProjectName} | Duration: {Duration}ms | Tasks: {TaskCount}",
                project.Name, reanalysisDuration.TotalMilliseconds.ToString("F0"), analysis.TotalTasks);
        }


        /// <summary>
        /// Leaves out each project whose analysis waits on a person's answer (TASK-170): its open question holds it, read
        /// from the decision store, so the wait survives a restart.
        /// </summary>
        private async Task<List<Project>> WithoutOpenQuestionsAsync(List<Project> projects)
        {
            var ready = new List<Project>();
            foreach (var project in projects)
            {
                if (await _projectService.AnalysisWaitsOnPersonAsync(project.Id))
                    _logger.LogDebug("Skipping project {ProjectName} - its analysis waits on a person's answer", project.Name);
                else
                    ready.Add(project);
            }
            return ready;
        }
    }
}
