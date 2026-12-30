using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using System.Text.Json;
using System.Diagnostics;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Background service that monitors projects awaiting verification and runs validation checks.
    /// Automatically creates fix tasks if verification fails.
    /// </summary>
    public class WyvernVerificationService : PeriodicBackgroundService
    {
        private readonly ILogger<WyvernVerificationService> _logger;
        private readonly ProjectService _projectService;
        private readonly SemaphoreSlim _projectThrottle;
        private const int MaxConcurrentProjects = 3;
        private readonly int _defaultTimeout;
        private readonly bool _autoCreateFixTasks;
        private readonly bool _requireAllChecksPassing;
        private readonly VerificationFixLimits _fixLimits;
        private readonly bool _requireCommandSandbox;
        private readonly ProjectNotificationService? _notifications;

        protected override ILogger Logger => _logger;

        public WyvernVerificationService(
            ILogger<WyvernVerificationService> logger,
            ProjectService projectService,
            IConfiguration configuration,
            int checkIntervalSeconds = 30,
            ProjectNotificationService? notifications = null)
            : base(TimeSpan.FromSeconds(checkIntervalSeconds))
        {
            _logger = logger;
            _projectService = projectService;
            _projectThrottle = new SemaphoreSlim(MaxConcurrentProjects, MaxConcurrentProjects);

            var verificationConfig = configuration.GetSection("KoboldLair:Verification");
            _defaultTimeout = verificationConfig.GetValue<int>("TimeoutSeconds", 600);
            _autoCreateFixTasks = verificationConfig.GetValue<bool>("AutoCreateFixTasks", true);
            _requireAllChecksPassing = verificationConfig.GetValue<bool>("RequireAllChecksPassing", false);
            // A check that cannot pass never files fix tasks without end (TASK-263)
            _fixLimits = new VerificationFixLimits(Math.Max(1, verificationConfig.GetValue("MaxFixRounds", 3)));
            _notifications = notifications;
            _requireCommandSandbox = configuration.GetValue("KoboldLair:Security:RequireCommandSandbox", false);
        }

        protected override async Task ExecuteCycleAsync(CancellationToken stoppingToken)
        {
            var projects = _projectService.GetProjectsByStatus(ProjectStatus.AwaitingVerification)
                .Where(p => p.ExecutionState == ProjectExecutionState.Running)
                .ToList();
            // Each verification goes on past this cycle (TASK-322): one project's build or test suite, up to its timeout, no
            // longer holds up another project's verification
            foreach (var project in projects)
                if (!ProjectWork.TryStart(project.Id, () => RunVerificationAsync(project, stoppingToken)))
                    _logger.LogDebug("{Name} is still being verified", project.Name);
        }

        protected internal virtual async Task RunVerificationAsync(Project project, CancellationToken stoppingToken)
        {
            await _projectThrottle.WaitAsync(stoppingToken);
            var (statusBefore, startedBefore) = (project.VerificationStatus, project.VerificationStartedAt);
            DateTime? startedAt = null;
            try
            {
                if (_projectService.GetProject(project.Id)?.Status != ProjectStatus.AwaitingVerification)
                    return; // it moved on while this waited for its turn
                _logger.LogInformation("Starting verification: {Name}", project.Name);
                
                // Update status
                project.VerificationStatus = VerificationStatus.InProgress;
                project.VerificationStartedAt = startedAt = DateTime.UtcNow;
                _projectService.UpdateProject(project);

                // Load Wyrm recommendations
                var wyrmRecommendationPath = Path.Combine(project.Paths.Output, "wyrm-recommendation.json");
                WyrmRecommendation? wyrmRec = null;
                if (File.Exists(wyrmRecommendationPath))
                {
                    var json = await File.ReadAllTextAsync(wyrmRecommendationPath, stoppingToken);
                    wyrmRec = JsonSerializer.Deserialize<WyrmRecommendation>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }

                // Get verification steps (from Wyrm or auto-detect)
                var verificationSteps = wyrmRec?.VerificationSteps ?? await AutoDetectVerificationStepsAsync(project, wyrmRec);

                if (!verificationSteps.Any())
                {
                    if (Superseded(project, startedAt))
                        return;
                    _logger.LogWarning("No verification steps found for {Name}, skipping verification", project.Name);
                    project.VerificationStatus = VerificationStatus.Skipped;
                    project.VerificationCompletedAt = DateTime.UtcNow;
                    project.VerificationReport = "No verification steps configured.";
                    _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.Completed);
                    _logger.LogInformation("Project {Name} completed (verification skipped)", project.Name);
                    return;
                }

                // Execute verification checks
                var checks = new List<VerificationCheck>();
                var reportLines = new List<string>
                {
                    "# Verification Report",
                    $"**Project**: {project.Name}",
                    $"**Started**: {startedAt:yyyy-MM-dd HH:mm:ss} UTC",
                    "",
                    "## Checks Executed",
                    ""
                };

                foreach (var step in verificationSteps)
                {
                    var check = await VerificationCheckRunner.RunAsync(project, step, _defaultTimeout, stoppingToken, _requireCommandSandbox);
                    checks.Add(check);
                    if (Superseded(project, startedAt))
                        return;

                    reportLines.Add($"### {step.CheckType} - {(check.Passed ? "✅ PASSED" : "❌ FAILED")}");
                    reportLines.Add($"**Command**: `{step.Command}`");
                    reportLines.Add($"**Duration**: {check.DurationSeconds:F2}s");
                    reportLines.Add($"**Exit Code**: {check.ExitCode}");
                    if (!string.IsNullOrEmpty(check.Output))
                    {
                        reportLines.Add("**Output**:");
                        reportLines.Add("```");
                        reportLines.Add(check.Output.Length > 2000 ? check.Output.Substring(0, 2000) + "..." : check.Output);
                        reportLines.Add("```");
                    }
                    reportLines.Add("");
                }

                // Determine overall status
                var criticalFailed = checks.Where(c => c.Priority == VerificationCheckPriority.Critical && !c.Passed).ToList();
                var highFailed = checks.Where(c => c.Priority == VerificationCheckPriority.High && !c.Passed).ToList();
                var anyFailed = checks.Any(c => !c.Passed);

                bool verificationPassed = _requireAllChecksPassing ? !anyFailed : criticalFailed.Count == 0;

                project.VerificationStatus = verificationPassed ? VerificationStatus.Passed : VerificationStatus.Failed;
                project.VerificationCompletedAt = DateTime.UtcNow;
                project.VerificationChecks = checks;

                reportLines.Add("## Summary");
                reportLines.Add($"**Status**: {(verificationPassed ? "✅ PASSED" : "❌ FAILED")}");
                reportLines.Add($"**Total Checks**: {checks.Count}");
                reportLines.Add($"**Passed**: {checks.Count(c => c.Passed)}");
                reportLines.Add($"**Failed**: {checks.Count(c => !c.Passed)}");
                reportLines.Add($"**Critical Failures**: {criticalFailed.Count}");
                reportLines.Add($"**High Priority Failures**: {highFailed.Count}");

                project.VerificationReport = string.Join("\n", reportLines);
                _projectService.UpdateProject(project);

                // Create fix tasks if failures detected and auto-create enabled
                if (!verificationPassed && _autoCreateFixTasks)
                {
                    var outcome = await CreateFixTasksAsync(project, checks.Where(c => !c.Passed).ToList(), stoppingToken);
                    if (outcome.GaveUp.Count > 0)
                    {
                        GiveUp(project, startedAt, outcome.GaveUp);
                        return;
                    }
                    _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.InProgress);
                    _logger.LogInformation("Verification failed for {Name}, created fix tasks", project.Name);
                }
                else
                {
                    _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.Completed);
                    _logger.LogInformation("Project {Name} completed (verification {Status})", project.Name, project.VerificationStatus);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                if (startedAt != null && Superseded(project, startedAt))
                    return;
                // Cut off by the server's stop (TASK-358): no result, no fix task, and the project still awaits its
                // verification, which starts again after the restart. A step cut off used to count as failed
                _logger.LogInformation("Verification of {Name} stopped with the server; it runs again after the restart", project.Name);
                project.VerificationStatus = statusBefore;
                project.VerificationStartedAt = startedBefore;
                _projectService.UpdateProject(project);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Verification failed: {Name}", project.Name);
                if (Superseded(project, startedAt))
                    return;
                project.VerificationStatus = VerificationStatus.Failed;
                project.VerificationCompletedAt = DateTime.UtcNow;
                project.VerificationReport = $"Verification error: {ex.Message}";
                _projectService.UpdateProject(project);
            }
            finally
            {
                _projectThrottle.Release();
            }
        }

        /// <summary>
        /// Whether the project moved on while it was verified (TASK-385): its specification changed, the verification was
        /// skipped or started over, or a task was retried. What it found is of other work, so nothing of it is recorded or filed.
        /// </summary>
        private bool Superseded(Project project, DateTime? startedAt)
        {
            if (_projectService.IsBeingVerified(project.Id, startedAt))
                return false;
            _logger.LogInformation("Verification of {Name} is out of date: the project moved on meanwhile", project.Name);
            return true;
        }

        private static readonly TechStackDetector[] TechStackDetectors =
        [
            new(
                TechStackKeywords: ["NET", "csharp"],
                Languages: ["csharp"],
                FilePatterns: [".csproj", ".sln", ".slnx"],
                Steps:
                [
                    ("build", "dotnet build", "Critical", ".NET build verification"),
                    ("test", "dotnet test", "High", ".NET unit tests")
                ]),
            new(
                TechStackKeywords: ["Node", "npm"],
                Languages: ["javascript", "typescript"],
                FilePatterns: ["package.json"],
                Steps:
                [
                    ("build", "npm run build", "Critical", "Node.js build verification"),
                    ("test", "npm test", "High", "Node.js unit tests")
                ]),
            new(
                TechStackKeywords: [],
                Languages: ["python"],
                FilePatterns: ["requirements.txt", "setup.py", "pyproject.toml"],
                Steps:
                [
                    ("test", "pytest", "High", "Python unit tests")
                ]),
            new(
                TechStackKeywords: ["Go", "golang"],
                Languages: ["go"],
                FilePatterns: ["go.mod", "go.sum"],
                Steps:
                [
                    ("build", "go build ./...", "Critical", "Go build verification"),
                    ("test", "go test ./...", "High", "Go unit tests")
                ]),
            new(
                TechStackKeywords: ["Rust", "cargo"],
                Languages: ["rust"],
                FilePatterns: ["Cargo.toml", "Cargo.lock"],
                Steps:
                [
                    ("build", "cargo build", "Critical", "Rust build verification"),
                    ("test", "cargo test", "High", "Rust unit tests")
                ]),
            new(
                TechStackKeywords: ["Java", "Maven", "Gradle"],
                Languages: ["java"],
                FilePatterns: ["pom.xml", "build.gradle", "build.gradle.kts"],
                Steps:
                [
                    ("build", "mvn compile -q", "Critical", "Java build verification"),
                    ("test", "mvn test -q", "High", "Java unit tests")
                ]),
            new(
                TechStackKeywords: ["C++", "CMake", "cpp"],
                Languages: ["cpp", "c++"],
                FilePatterns: ["CMakeLists.txt", "Makefile"],
                Steps:
                [
                    ("build", "cmake --build . --config Release", "Critical", "C++ build verification")
                ])
        ];

        private Task<List<VerificationStepDefinition>> AutoDetectVerificationStepsAsync(
            Project project,
            WyrmRecommendation? wyrmRec)
        {
            var steps = new List<VerificationStepDefinition>();
            var workspace = ProjectWorkspace.For(project);
            var workspaceFiles = Directory.Exists(workspace)
                ? Directory.GetFiles(workspace, "*", SearchOption.TopDirectoryOnly)
                : Array.Empty<string>();

            var techStack = wyrmRec?.TechnicalStack ?? new List<string>();
            var languages = wyrmRec?.RecommendedLanguages ?? new List<string>();

            foreach (var detector in TechStackDetectors)
            {
                bool matched =
                    detector.TechStackKeywords.Any(kw => techStack.Any(t => t.Contains(kw, StringComparison.OrdinalIgnoreCase))) ||
                    detector.Languages.Any(l => languages.Contains(l)) ||
                    detector.FilePatterns.Any(fp => workspaceFiles.Any(f => f.EndsWith(fp)));

                if (!matched) continue;

                foreach (var (checkType, command, priority, description) in detector.Steps)
                {
                    steps.Add(new VerificationStepDefinition
                    {
                        CheckType = checkType,
                        Command = command,
                        Priority = priority,
                        Description = description,
                        TimeoutSeconds = 600
                    });
                }
            }

            return Task.FromResult(steps);
        }

        private sealed record TechStackDetector(
            string[] TechStackKeywords,
            string[] Languages,
            string[] FilePatterns,
            (string CheckType, string Command, string Priority, string Description)[] Steps);

        /// <summary>
        /// Verification cannot pass (TASK-263): no more fix tasks, the project fails with the report saying why, and the
        /// person is told (the bell and Needs you).
        /// </summary>
        private void GiveUp(Project project, DateTime? startedAt, IReadOnlyList<VerificationGiveUp> gaveUp)
        {
            var lines = gaveUp.Select(g => $"- {g.Check.CheckType} (`{g.Check.Command}`): {g.Reason}");
            project.VerificationReport += "\n\n## Gave up\n" + string.Join("\n", lines) +
                                          "\n\nNo further fix task is filed: fix the cause, then retry the project's verification.";
            project.Tracking.ErrorMessage = "Verification gave up: " +
                                            string.Join("; ", gaveUp.Select(g => $"{g.Check.CheckType}: {g.Reason}"));
            _projectService.UpdateProject(project);
            _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.Failed);
            _notifications?.Notify(project.Name, ProjectNotificationService.VerificationFailedType,
                $"Verification of {project.Name} gave up: " + string.Join("; ", gaveUp.Select(g => $"{g.Check.CheckType} {g.Reason}")));
            _logger.LogWarning("Verification of {Name} gave up: {Checks}", project.Name,
                string.Join(", ", gaveUp.Select(g => g.Check.CheckType)));
        }

        private async Task<VerificationFixOutcome> CreateFixTasksAsync(Project project, List<VerificationCheck> failedChecks,
            CancellationToken stoppingToken)
        {
            var taskFilePath = Path.Combine(project.Paths.Output, "tasks", VerificationFixTasks.FileName);
            var outcome = await VerificationFixTasks.AddAsync(taskFilePath, failedChecks, _fixLimits, _logger);
            if (outcome.Added.Count == 0)
                return outcome;

            if (!project.Paths.TaskFiles.ContainsKey(VerificationFixTasks.AreaName))
            {
                project.Paths.TaskFiles[VerificationFixTasks.AreaName] = taskFilePath;
                _projectService.UpdateProject(project);
            }
            return outcome;
        }
    }
}
