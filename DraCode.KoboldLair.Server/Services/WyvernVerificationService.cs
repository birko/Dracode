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
        private readonly bool _enabled;
        private readonly bool _skipImported;

        /// <summary>Errors of the verification itself in a row, per project; at this many it gives up (TASK-397).</summary>
        private const int MaxErrorsInARow = 3;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _errors = new();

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
            _enabled = verificationConfig.GetValue("Enabled", true);
            _skipImported = verificationConfig.GetValue("SkipForImportedProjects", false);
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

                if (SkippedByConfiguration(project) is { } why)
                {
                    Skip(project, startedAt, why);
                    return;
                }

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

                // Wyrm's steps, else those of the project's build files: an empty list is no answer either (TASK-397)
                var verificationSteps = wyrmRec?.VerificationSteps is { Count: > 0 } given
                    ? given
                    : VerificationStepDetector.Detect(ProjectWorkspace.For(project), wyrmRec);

                if (!verificationSteps.Any())
                {
                    Skip(project, startedAt, "No verification steps configured, and no build file was found to choose them by.");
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
                        _errors.TryRemove(project.Id, out _);
                        GiveUp(project, startedAt, outcome.GaveUp
                            .Select(g => ($"{g.Check.CheckType} (`{g.Check.Command}`)", g.Reason)).ToList());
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
                _errors.TryRemove(project.Id, out _);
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
                // Tried again next cycle, but not without end and without a word to anyone (TASK-397)
                var errors = _errors.AddOrUpdate(project.Id, 1, (_, n) => n + 1);
                if (errors < MaxErrorsInARow)
                {
                    _projectService.UpdateProject(project);
                    return;
                }
                _errors.TryRemove(project.Id, out _);
                GiveUp(project, startedAt, [("verification", $"it could not be carried out {errors} times in a row: {ex.Message}")]);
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

        /// <summary>Why the configuration has this project's verification skipped (TASK-397), or null when it is verified.</summary>
        private string? SkippedByConfiguration(Project project) =>
            !_enabled ? "Verification is switched off (KoboldLair:Verification:Enabled)."
            : _skipImported && project.Metadata.TryGetValue("IsExistingProject", out var imported) && imported == "true"
                ? "Verification is switched off for imported projects (KoboldLair:Verification:SkipForImportedProjects)."
                : null;

        /// <summary>Completes the project without checks, its report saying why.</summary>
        private void Skip(Project project, DateTime? startedAt, string why)
        {
            if (Superseded(project, startedAt))
                return;
            project.VerificationStatus = VerificationStatus.Skipped;
            project.VerificationCompletedAt = DateTime.UtcNow;
            project.VerificationReport = why;
            _projectService.UpdateProject(project);
            _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.Completed);
            _logger.LogInformation("Project {Name} completed (verification skipped): {Why}", project.Name, why);
        }

        /// <summary>
        /// Verification cannot pass (TASK-263): no more fix tasks, the project fails with the report saying why, and the
        /// person is told (the bell and Needs you).
        /// </summary>
        private void GiveUp(Project project, DateTime? startedAt, IReadOnlyList<(string Check, string Reason)> gaveUp)
        {
            var lines = gaveUp.Select(g => $"- {g.Check}: {g.Reason}");
            project.VerificationReport += "\n\n## Gave up\n" + string.Join("\n", lines) +
                                          "\n\nNo further fix task is filed: fix the cause, then retry the project's verification.";
            project.Tracking.ErrorMessage = ProjectService.VerificationGaveUpPrefix +
                                            string.Join("; ", gaveUp.Select(g => $"{g.Check}: {g.Reason}"));
            _projectService.UpdateProject(project);
            _projectService.TryEndVerification(project.Id, startedAt, ProjectStatus.Failed);
            _notifications?.Notify(project.Name, ProjectNotificationService.VerificationFailedType,
                $"Verification of {project.Name} gave up: " + string.Join("; ", gaveUp.Select(g => $"{g.Check} {g.Reason}")));
            _logger.LogWarning("Verification of {Name} gave up: {Checks}", project.Name,
                string.Join(", ", gaveUp.Select(g => g.Check)));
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
