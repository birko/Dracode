using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using static DraCode.KoboldLair.Server.Helpers.LogFormatHelper;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Background service that picks up analyzed projects, creates Drakes for each task file,
    /// and starts Kobolds to execute tasks. This bridges the gap between Wyvern analysis
    /// and actual task execution.
    /// </summary>
    public class DrakeExecutionService : PeriodicBackgroundService
    {
        private readonly ILogger<DrakeExecutionService> _logger;
        private readonly ProjectService _projectService;
        private readonly DrakeFactory _drakeFactory;
        private readonly ProjectNotificationService? _notificationService;
        private readonly int _maxKoboldIterations;

        // Bounds the areas at work at once, across projects, to avoid overwhelming resources (per project before TASK-321)
        private readonly SemaphoreSlim _projectThrottle;
        private const int MaxConcurrentProjects = 5;

        protected override ILogger Logger => _logger;

        public DrakeExecutionService(
            ILogger<DrakeExecutionService> logger,
            ProjectService projectService,
            DrakeFactory drakeFactory,
            ProjectNotificationService? notificationService = null,
            int executionIntervalSeconds = 30,
            int maxKoboldIterations = 100)
            : base(TimeSpan.FromSeconds(executionIntervalSeconds))
        {
            _logger = logger;
            _projectService = projectService;
            _drakeFactory = drakeFactory;
            _notificationService = notificationService;
            _maxKoboldIterations = maxKoboldIterations;
            _projectThrottle = new SemaphoreSlim(MaxConcurrentProjects, MaxConcurrentProjects);
        }

        /// <summary>
        /// Splits the analyzed/in-progress projects into those Drake should process this cycle, those whose
        /// execution state is not Running, and those whose per-project Drake is switched off.
        /// </summary>
        public static DrakeCycleSelection SelectProjects(IEnumerable<Project> allProjects, Func<string, bool> isDrakeEnabled)
        {
            var candidates = allProjects
                .Where(p => p.Status == ProjectStatus.Analyzed || p.Status == ProjectStatus.InProgress)
                .ToList();
            var running = candidates.Where(p => p.ExecutionState == ProjectExecutionState.Running).ToList();
            var paused = candidates.Where(p => p.ExecutionState != ProjectExecutionState.Running).ToList();

            var toProcess = new List<Project>();
            var drakeDisabled = new List<Project>();
            foreach (var project in running)
            {
                bool enabled;
                try { enabled = isDrakeEnabled(project.Id); }
                catch (Exception) { enabled = false; } // e.g. the project was deleted mid-cycle
                (enabled ? toProcess : drakeDisabled).Add(project);
            }

            return new DrakeCycleSelection(toProcess, paused, drakeDisabled);
        }

        private bool IsDrakeEnabled(string projectId) => _projectService.IsAgentEnabled(projectId, "drake");

        /// <summary>
        /// Executes a single cycle: find analyzed projects, create Drakes, execute tasks
        /// </summary>
        protected override async Task ExecuteCycleAsync(CancellationToken cancellationToken)
        {
            var selection = SelectProjects(_projectService.GetAllProjects(), IsDrakeEnabled);
            var projectsToProcess = selection.ToProcess;

            foreach (var skipped in selection.Paused)
            {
                _logger.LogDebug("⏸️ Skipping project {ProjectName} - execution state: {State}",
                    skipped.Name, skipped.ExecutionState);
            }

            foreach (var disabled in selection.DrakeDisabled)
            {
                _logger.LogInformation("⏭️ Skipping project {ProjectName} - Drake disabled", disabled.Name);
            }

            if (projectsToProcess.Count == 0)
            {
                _logger.LogDebug("No analyzed or in-progress projects to process");
                return;
            }

            _logger.LogInformation("🔄 Processing {Count} project(s) (max {Max} concurrent)", projectsToProcess.Count, MaxConcurrentProjects);

            // Each project's work goes on past this cycle, so one project's long run never holds up another's next
            // task (TASK-290); within it, each area's work goes on past it too (TASK-321). A project or area whose work
            // is still going is left for a later cycle: a Drake's reload never runs beside its own runs
            foreach (var project in projectsToProcess)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                if (!ProjectWork.TryStart(project.Id, () => RunProjectAsync(project, cancellationToken)))
                    _logger.LogDebug("[Drake] {ProjectName} is still working from an earlier cycle", project.Name);
            }
        }

        private async Task RunProjectAsync(Project project, CancellationToken cancellationToken)
        {
            try
            {
                await ProcessProjectAsync(project, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Error processing project {ProjectName}", project.Name);
            }
        }

        /// <summary>
        /// One area's work, whole (TASK-321): its Drake's reload, orphan recovery and runs, within the limit of areas at
        /// work at once. Started per area, so a ready task in one area no longer waits for another area's run.
        /// </summary>
        private async Task RunAreaAsync(Drake drake, string drakeName, Project project, CancellationToken cancellationToken)
        {
            await _projectThrottle.WaitAsync(cancellationToken);
            try
            {
                await ProcessDrakeTasksAsync(drake, drakeName, project, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Error processing {DrakeName} of project {ProjectName}", drakeName, project.Name);
            }
            finally
            {
                _projectThrottle.Release();
            }
        }

        /// <summary>
        /// Processes a single project: creates Drakes if needed and executes tasks
        /// </summary>
        protected virtual async Task ProcessProjectAsync(Project project, CancellationToken cancellationToken)
        {
            _logger.LogDebug("[Drake] Processing project: {ProjectName} (Status: {Status})", project.Name, project.Status);

            var projectStart = DateTime.UtcNow;

            // Ensure Drakes exist for all task files (returns drake name with drake)
            var drakesWithNames = EnsureDrakesForProject(project);

            if (drakesWithNames.Count == 0)
            {
                _logger.LogWarning("[Drake] No Drakes created for project {ProjectName} - no task files found or all areas complete/blocked", project.Name);
                ReportUnreadableTaskFiles(project, CountTasksFromAllFiles(project, _logger)); // TASK-291: an unreadable area gets no Drake
                return;
            }

            // Transition to InProgress if currently Analyzed
            if (project.Status == ProjectStatus.Analyzed)
            {
                _projectService.UpdateProjectStatus(project.Id, ProjectStatus.InProgress);
                _logger.LogInformation("📋 Project {ProjectName} transitioned to InProgress", project.Name);
            }

            // Each area's work goes on past this project's work (TASK-321): an area whose work is still going is not
            // started again, and a ready task in another area of the project no longer waits for it
            foreach (var (drake, drakeName) in drakesWithNames)
                if (!ProjectWork.TryStart(drakeName, () => RunAreaAsync(drake, drakeName, project, cancellationToken)))
                    _logger.LogDebug("[Drake] {DrakeName} is still working from an earlier cycle", drakeName);

            var projectDuration = DateTime.UtcNow - projectStart;
            _logger.LogDebug("[Drake] Project {ProjectName} cycle completed in {Duration}ms", project.Name, projectDuration.TotalMilliseconds.ToString("F0"));

            // Check if all tasks are complete and clean up finished Drakes
            await CheckProjectCompletionAsync(project, drakesWithNames);
        }

        /// <summary>
        /// Ensures Drakes exist for all task files in the project
        /// </summary>
        /// <returns>List of tuples containing the Drake and its name for tracking</returns>
        private List<(Drake Drake, string Name)> EnsureDrakesForProject(Project project)
        {
            var drakes = new List<(Drake Drake, string Name)>();

            if (project.Paths.TaskFiles == null || project.Paths.TaskFiles.Count == 0)
            {
                _logger.LogWarning("Project {ProjectName} has no task files", project.Name);
                return drakes;
            }

            var currentDrakeCount = _drakeFactory.GetActiveDrakeCountForProject(project.Id);
            _logger.LogDebug("Project {ProjectName} currently has {Count} active Drake(s)", project.Name, currentDrakeCount);

            foreach (var (areaName, taskFilePath) in project.Paths.TaskFiles)
            {
                // Paths are pre-resolved by ProjectRepository, normalize for safety
                var normalizedPath = Path.GetFullPath(taskFilePath);
                var drakeName = $"{project.Name}:{areaName}";

                // Check if Drake already exists
                var existingDrake = _drakeFactory.GetDrake(drakeName);
                if (existingDrake != null)
                {
                    _logger.LogDebug("Using existing Drake {DrakeName}", drakeName);
                    drakes.Add((existingDrake, drakeName));
                    continue;
                }

                // Verify task file exists
                if (!File.Exists(normalizedPath))
                {
                    _logger.LogWarning("Task file not found: {TaskFilePath}", normalizedPath);
                    continue;
                }

                // Check if this area is already complete (all tasks done)
                if (IsAreaComplete(normalizedPath))
                {
                    _logger.LogDebug("Skipping Drake creation for {DrakeName} - all tasks already complete", drakeName);
                    continue;
                }

                // Check if all tasks in this area are blocked by dependencies (NEW)
                if (IsAreaFullyBlocked(normalizedPath))
                {
                    _logger.LogDebug("Skipping Drake creation for {DrakeName} - all unassigned tasks blocked by dependencies", drakeName);
                    continue;
                }

                // No count check here (TASK-316): the project's Drake limit bounds the Drakes doing work, which take a
                // work slot before they start tasks (ProcessDrakeTasksAsync). Checked here, an area that needed its Drake
                // only to wait took the one slot, and an area with ready work behind it got no Drake

                try
                {
                    var drake = _drakeFactory.CreateDrake(
                        taskFilePath: normalizedPath,
                        drakeName: drakeName,
                        specificationPath: project.Paths.Specification,
                        projectId: project.Id
                    );

                    drakes.Add((drake, drakeName));
                    _logger.LogInformation("🐉 Created Drake {DrakeName} for project {ProjectName}",
                        drakeName, project.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to create Drake {DrakeName}", drakeName);
                }
            }

            return drakes;
        }

        /// <summary>
        /// Processes tasks for a single Drake - finds unassigned tasks and starts Kobolds
        /// </summary>
        protected virtual async Task ProcessDrakeTasksAsync(Drake drake, string drakeName, Project project, CancellationToken cancellationToken)
        {
            // Reload tasks from file to get current state (fixes stale Drake reuse bug)
            try
            {
                await drake.ReloadTasksFromFileAsync();
            }
            catch (TaskFileUnreadableException ex)
            {
                // TASK-291: this area waits; the completion check below reports it and keeps the project from finishing
                _logger.LogError(ex, "Drake {DrakeName} skips this cycle: its task file cannot be read", drakeName);
                return;
            }

            var stats = drake.GetStatistics();

            // A Drake with nothing running and nothing ready frees its work slot for another area (TASK-316); one with a
            // task running keeps it
            var running = drake.GetAllTasks().Any(t => t.Status is TaskStatus.NotInitialized or TaskStatus.Working);
            if (running)
                _drakeFactory.TryHoldWorkSlot(drakeName);
            else if (GetReadyTasks(drake).Count == 0)
                _drakeFactory.ReleaseWorkSlot(drakeName);

            _logger.LogDebug(
                "Drake stats for project {ProjectName}\n" +
                "  Tasks: {Total} (Unassigned: {Unassigned}, Working: {Working}, Done: {Done}, Failed: {Failed}, Blocked: {Blocked})",
                project.Name, stats.TotalTasks, stats.UnassignedTasks, stats.WorkingTasks, stats.DoneTasks, stats.FailedTasks, stats.BlockedTasks);

            // Log failed tasks but continue processing independent tasks
            if (stats.FailedTasks > 0)
            {
                var failedTasks = drake.GetAllTasks().Where(t => t.Status == TaskStatus.Failed).ToList();
                foreach (var task in failedTasks)
                {
                    _logger.LogError(
                        "❌ Failed task in project {ProjectName}\n" +
                        "  Task ID: {TaskId}\n" +
                        "  Task: {Task}\n" +
                        "  Error: {Error}",
                        project.Name,
                        ShortId(task.Id),
                        Truncate(task.Task),
                        task.ErrorMessage ?? "No error message");
                }

                if (stats.BlockedTasks > 0)
                {
                    _logger.LogWarning(
                        "🟠 Project {ProjectName}: {BlockedCount} task(s) blocked by failed dependencies",
                        project.Name, stats.BlockedTasks);
                }

                // Continue processing - independent tasks without dependencies on failed ones can still run
            }

            // Skip if no unassigned tasks
            if (stats.UnassignedTasks == 0)
            {
                _logger.LogDebug("No unassigned tasks for this Drake");
                return;
            }

            // Find tasks that are unassigned and ready (no pending dependencies)
            var tasksToExecute = GetReadyTasks(drake);
            
            if (tasksToExecute.Count == 0)
            {
                // Unassigned tasks but none ready: unload only what creation would not have made (TASK-287)
                if (MayUnloadIdleDrake(drake.GetAllTasks()))
                {
                    _logger.LogInformation(
                        "🔄 Drake {DrakeName} for project {ProjectName} has {UnassignedCount} unassigned task(s) but all are blocked by dependencies. Unloading Drake to free up resources.",
                        drakeName, project.Name, stats.UnassignedTasks);
                    
                    var removed = await _drakeFactory.RemoveDrakeAsync(drakeName);
                    if (removed)
                    {
                        _logger.LogInformation(
                            "✓ Drake {DrakeName} unloaded successfully. It will be recreated when dependencies are resolved.",
                            drakeName);
                    }
                }
                else
                {
                    _logger.LogDebug("No ready tasks to execute (all unassigned tasks have unmet dependencies)");
                }
                return;
            }

            // Work starts only in a work slot (TASK-316): the project's Drake limit bounds the Drakes doing work
            if (!_drakeFactory.TryHoldWorkSlot(drakeName))
            {
                _logger.LogDebug("Drake {DrakeName} has {Count} ready task(s) and waits for a work slot: the project's other " +
                    "Drakes are working at its Drake limit", drakeName, tasksToExecute.Count);
                return;
            }

            // Log priority-based task ordering
            if (tasksToExecute.Count > 1)
            {
                _logger.LogDebug(
                    "Task execution order (by priority): {Tasks}",
                    string.Join(", ", tasksToExecute.Select(t => 
                        $"[{t.Task.Priority}] {t.Task.Task.Substring(0, Math.Min(30, t.Task.Task.Length))}")));
            }

            _logger.LogInformation("Found {Count} ready task(s) to execute in project {ProjectName}", tasksToExecute.Count, project.Name);

            // Execute all ready tasks in parallel (Kobold limits are enforced by the factory)
            var taskExecutions = tasksToExecute.Select(async item =>
            {
                var (task, agentType) = item;

                if (cancellationToken.IsCancellationRequested)
                    return;

                var taskStart = DateTime.UtcNow;

                try
                {
                    _logger.LogInformation(
                        "[Kobold] START {TaskId} | Type: {AgentType} | Task: {TaskPreview}",
                        ShortId(task.Id),
                        agentType,
                        Truncate(task.Task));

                    // Execute the task (this summons a Kobold and runs it)
                    var result = await drake.ExecuteTaskAsync(
                        task,
                        agentType,
                        maxIterations: _maxKoboldIterations,
                        messageCallback: (level, msg) => _logger.LogInformation("[{Level}] {Message}", level, msg),
                        // The service's stopping token: on shutdown the run saves its plan and ends, and the host waits
                        // for this cycle to finish (TASK-121)
                        cancellationToken: cancellationToken
                    );

                    var taskDuration = DateTime.UtcNow - taskStart;

                    if (result == null)
                    {
                        _logger.LogDebug(
                            "[Kobold] DEFERRED {TaskId} | Kobold limit reached for project {ProjectName}",
                            ShortId(task.Id),
                            project.Name);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "[Kobold] COMPLETE {TaskId} | Type: {AgentType} | Duration: {Duration}ms",
                            ShortId(task.Id),
                            agentType,
                            taskDuration.TotalMilliseconds.ToString("F0"));

                        // Warn if task took too long
                        if (taskDuration.TotalMinutes > 10)
                        {
                            _logger.LogWarning(
                                "[Kobold] SLOW {TaskId} | Task took {Duration}min",
                                ShortId(task.Id),
                                taskDuration.TotalMinutes.ToString("F1"));
                        }
                    }
                }
                catch (Exception ex)
                {
                    var taskDuration = DateTime.UtcNow - taskStart;
                    _logger.LogError(ex,
                        "[Kobold] FAILED {TaskId} | Type: {AgentType} | Duration: {Duration}ms",
                        ShortId(task.Id),
                        agentType,
                        taskDuration.TotalMilliseconds.ToString("F0"));
                }
            });

            await Task.WhenAll(taskExecutions);
        }

        /// <summary>
        /// Gets tasks that are ready to execute (unassigned and dependencies met)
        /// </summary>
        private List<(TaskRecord Task, string AgentType)> GetReadyTasks(Drake drake)
        {
            return drake.GetUnassignedTasks();
        }

        /// <summary>
        /// Checks if all tasks in the project are complete and updates status.
        /// Also removes completed Drakes to free up resources for other areas.
        /// </summary>
        private async Task CheckProjectCompletionAsync(Project project, List<(Drake Drake, string Name)> drakesWithNames)
        {
            var drakesToRemove = new List<string>();

            // An area still at work is left alone (TASK-321): its Drake is not removed under its own runs, and the project
            // waits for it, since a task's Done reaches the file before its commit lands
            var busy = drakesWithNames.Where(d => ProjectWork.IsRunning(d.Name)).Select(d => d.Name).ToHashSet();

            // Check active Drakes for cleanup
            foreach (var (drake, drakeName) in drakesWithNames)
            {
                if (busy.Contains(drakeName))
                    continue;
                var stats = drake.GetStatistics();

                // Check if this individual Drake has completed all its tasks
                // Only remove if all tasks are done and no Kobolds are still working
                if (stats.TotalTasks > 0 && stats.DoneTasks == stats.TotalTasks && stats.WorkingTasks == 0)
                {
                    drakesToRemove.Add(drakeName);
                }
            }

            // Remove completed Drakes to free up resources
            foreach (var drakeName in drakesToRemove)
            {
                var removed = await _drakeFactory.RemoveDrakeAsync(drakeName);
                if (removed)
                {
                    var remainingCount = _drakeFactory.GetActiveDrakeCountForProject(project.Id);
                    _logger.LogInformation(
                        "🗑️ Removed completed Drake\n" +
                        "  Project: {ProjectName}\n" +
                        "  Drake: {DrakeName}\n" +
                        "  Remaining Drakes: {Count}", 
                        project.Name, drakeName, remainingCount);
                }
                else
                {
                    _logger.LogWarning(
                        "Failed to remove Drake {DrakeName} for project {ProjectName}", 
                        drakeName, project.Name);
                }
            }

            if (busy.Count > 0)
            {
                _logger.LogDebug("Project {ProjectName}: {Count} area(s) still at work; its completion is checked later",
                    project.Name, busy.Count);
                return;
            }

            // Count tasks from ALL task files, not just active Drakes
            // This ensures we don't mark a project complete if some areas have no Drake yet
            var count = CountTasksFromAllFiles(project, _logger);
            var (totalTasks, doneTasks) = (count.Total, count.Done);

            if (count.Unreadable.Count > 0)
            {
                ReportUnreadableTaskFiles(project, count);
            }
            else if (count.AllDone)
            {
                // Transition to AwaitingVerification instead of Completed
                _projectService.UpdateProjectStatus(project.Id, ProjectStatus.AwaitingVerification);
                _logger.LogInformation(
                    "✅ All tasks completed - project awaiting verification!\n" +
                    "  Project: {ProjectName}\n" +
                    "  Project ID: {ProjectId}\n" +
                    "  Total Tasks: {Count}",
                    project.Name, project.Id, totalTasks);

                // Notify user that all tasks are complete
                _notificationService?.NotifyProjectComplete(project.Name);
            }
            else
            {
                _logger.LogDebug(
                    "Project {ProjectName} progress: {Done}/{Total} tasks done",
                    project.Name, doneTasks, totalTasks);
            }
        }

        /// <summary>
        /// Checks if all tasks in an area are complete
        /// </summary>
        private bool IsAreaComplete(string taskFilePath)
        {
            try
            {
                var tracker = new TaskTracker();
                var loaded = tracker.LoadFromFile(taskFilePath);

                if (loaded == 0)
                {
                    return false;
                }

                var tasks = tracker.GetAllTasks();
                // A cancelled task won't be done (TASK-210), so it finishes its area like a done one
                return tasks.Count > 0 && tasks.All(t => t.Status is TaskStatus.Done or TaskStatus.Cancelled);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to check completion status for {Path}", taskFilePath);
                return false;
            }
        }

        /// <summary>
        /// Whether an area needs a live Drake whatever its unassigned tasks' dependencies say: to continue work with
        /// existing Kobolds, recover orphaned tasks (NotInitialized/Working with no active Kobold), report failed tasks,
        /// or time out a parked task's decision (only a Drake runs that sweep, FEATURE-027 D4).
        /// </summary>
        public static bool HasTasksNeedingADrake(IEnumerable<TaskRecord> tasks) =>
            tasks.Any(t => t.Status is TaskStatus.NotInitialized or TaskStatus.Working or TaskStatus.Failed
                || TaskLifecycle.IsParked(t.Status));

        /// <summary>
        /// Whether a Drake whose unassigned tasks are none of them ready may be removed: only when nothing in its area
        /// needs a live Drake (<see cref="HasTasksNeedingADrake"/>), the rule its creation follows. Removing it anyway
        /// (TASK-287, CR-11) made it live only inside a cycle, so failure recovery and the decision-expiry sweep, which
        /// work through the live Drakes, never saw a failed task or an overdue decision, and the area stalled silently.
        /// A running task needs it too: a removed Drake writes its task file no more, so the run's end would be lost (TASK-292).
        /// </summary>
        public static bool MayUnloadIdleDrake(IEnumerable<TaskRecord> tasks)
        {
            var all = tasks as IReadOnlyCollection<TaskRecord> ?? tasks.ToList();
            return all.Any(t => t.Status == TaskStatus.Unassigned) && !HasTasksNeedingADrake(all);
        }

        /// <summary>
        /// Checks if all unassigned tasks in an area are blocked by unfulfilled dependencies.
        /// Returns true if there are unassigned tasks but none are ready to execute.
        /// </summary>
        private bool IsAreaFullyBlocked(string taskFilePath)
        {
            try
            {
                var tracker = new TaskTracker();
                var loaded = tracker.LoadFromFile(taskFilePath);

                if (loaded == 0)
                {
                    return false;
                }

                var tasks = tracker.GetAllTasks();

                if (HasTasksNeedingADrake(tasks))
                {
                    return false;
                }

                var unassignedTasks = tasks.Where(t => t.Status == TaskStatus.Unassigned).ToList();

                // If no unassigned tasks, not blocked (either all done or all working)
                if (unassignedTasks.Count == 0)
                {
                    return false;
                }

                // Check if at least one unassigned task has all dependencies met
                var doneTasks = tasks.Where(t => t.Status == TaskStatus.Done).Select(t => t.Task).ToHashSet();

                // Load done tasks from ALL task files in the project for cross-area dependencies
                var projectDoneTasks = LoadDoneTasksFromProjectPath(taskFilePath);
                doneTasks.UnionWith(projectDoneTasks);

                foreach (var task in unassignedTasks)
                {
                    // Check if task has dependencies
                    var dependsOnMatch = System.Text.RegularExpressions.Regex.Match(
                        task.Task, @"\(depends on:\s*([^)]+)\)");

                    if (!dependsOnMatch.Success)
                    {
                        // No dependencies, task is ready
                        return false;
                    }

                    var dependencies = dependsOnMatch.Groups[1].Value
                        .Split(',')
                        .Select(d => d.Trim())
                        .Where(d => !string.IsNullOrEmpty(d));

                    bool allDepsMet = true;
                    foreach (var dep in dependencies)
                    {
                        var depMet = doneTasks.Any(doneTask =>
                            TaskTags.Is(doneTask, dep));
                        
                        if (!depMet)
                        {
                            allDepsMet = false;
                            break;
                        }
                    }

                    if (allDepsMet)
                    {
                        // At least one task is ready
                        return false;
                    }
                }

                // All unassigned tasks are blocked
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to check blocked status for {Path}, assuming not blocked", taskFilePath);
                return false; // On error, assume not blocked to avoid skipping Drake creation
            }
        }

        /// <summary>
        /// Loads done tasks from all task files in the project directory given a task file path.
        /// Helper method for checking cross-area dependencies.
        /// </summary>
        private HashSet<string> LoadDoneTasksFromProjectPath(string taskFilePath)
        {
            var doneTasks = new HashSet<string>();

            try
            {
                // Get project directory from task file path: ./projects/my-project/tasks/backend-tasks.md -> ./projects/my-project
                var taskFolder = Path.GetDirectoryName(taskFilePath);
                var projectDir = !string.IsNullOrEmpty(taskFolder) ? Path.GetDirectoryName(taskFolder) : null;
                if (string.IsNullOrEmpty(projectDir) || !Directory.Exists(projectDir))
                {
                    return doneTasks;
                }

                // Find all *-tasks.md files in the project task directory
                var taskDir = Path.Combine(projectDir, "tasks");
                if (!Directory.Exists(taskDir))
                {
                    return doneTasks;
                }

                var taskFiles = Directory.GetFiles(taskDir, "*-tasks.md");

                foreach (var file in taskFiles)
                {
                    // Skip the current task file (already loaded)
                    if (Path.GetFullPath(file) == Path.GetFullPath(taskFilePath))
                    {
                        continue;
                    }

                    var tracker = new TaskTracker();
                    tracker.LoadFromFile(file);
                    var tasks = tracker.GetAllTasks()
                        .Where(t => t.Status == TaskStatus.Done)
                        .Select(t => t.Task);

                    foreach (var task in tasks)
                    {
                        doneTasks.Add(task);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load done tasks from project for dependency checking");
            }

            return doneTasks;
        }

        /// <summary>
        /// Shows on the project which areas' task files cannot be read (TASK-291, CR-19): an area whose file is missing or
        /// unreadable is not an area with no tasks, and the project does not finish while one is.
        /// </summary>
        private void ReportUnreadableTaskFiles(Project project, ProjectTaskCount count)
        {
            if (count.Unreadable.Count == 0)
                return;

            var message = "Task files cannot be read, so the project cannot finish: " +
                          string.Join("; ", count.Unreadable.Select(u => $"{u.Area} ({u.Reason})"));
            _logger.LogError("Project {ProjectName}: {Message}", project.Name, message);
            if (project.Tracking.ErrorMessage != message)
            {
                _projectService.UpdateProjectStatus(project.Id, project.Status, message);
            }
        }

        /// <summary>
        /// Counts total and completed tasks from all task files in the project, read directly from the files so an area
        /// without an active Drake counts too. A file that is missing or cannot be read is listed in
        /// <see cref="ProjectTaskCount.Unreadable"/> rather than skipped (TASK-291, CR-19): skipped, its area counted as
        /// empty and the project could finish without its tasks.
        /// </summary>
        public static ProjectTaskCount CountTasksFromAllFiles(Project project, ILogger? logger = null)
        {
            var totalTasks = 0;
            var doneTasks = 0;
            var unreadable = new List<UnreadableTaskFile>();

            if (project.Paths.TaskFiles == null || project.Paths.TaskFiles.Count == 0)
            {
                return new ProjectTaskCount(0, 0, unreadable);
            }

            foreach (var (areaName, taskFilePath) in project.Paths.TaskFiles)
            {
                var normalizedPath = Path.GetFullPath(taskFilePath);

                if (!File.Exists(normalizedPath) && !File.Exists(Path.ChangeExtension(normalizedPath, ".json")))
                {
                    logger?.LogWarning("Task file not found when checking completion: {Path}", normalizedPath);
                    unreadable.Add(new UnreadableTaskFile(areaName, normalizedPath, "file not found"));
                    continue;
                }

                try
                {
                    var tracker = new TaskTracker();
                    var loaded = tracker.LoadFromFile(normalizedPath);

                    if (loaded > 0)
                    {
                        var tasks = tracker.GetAllTasks();
                        totalTasks += tasks.Count;
                        doneTasks += tasks.Count(t => t.Status is TaskStatus.Done or TaskStatus.Cancelled); // TASK-210
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Failed to read task file {Path} for completion check", normalizedPath);
                    unreadable.Add(new UnreadableTaskFile(areaName, normalizedPath, ex.Message));
                }
            }

            return new ProjectTaskCount(totalTasks, doneTasks, unreadable);
        }

    }

    /// <summary>An area's task file that could not be read when counting a project's tasks (TASK-291).</summary>
    public sealed record UnreadableTaskFile(string Area, string Path, string Reason);

    /// <summary>
    /// A project's tasks counted across its task files (TASK-291). The project is finished only when every file was read
    /// and every task is done or cancelled.
    /// </summary>
    public sealed record ProjectTaskCount(int Total, int Done, IReadOnlyList<UnreadableTaskFile> Unreadable)
    {
        public bool AllDone => Unreadable.Count == 0 && Total > 0 && Done == Total;
    }

    /// <summary>
    /// One Drake cycle's project split — see <see cref="DrakeExecutionService.SelectProjects"/>
    /// </summary>
    public sealed record DrakeCycleSelection(List<Project> ToProcess, List<Project> Paused, List<Project> DrakeDisabled);
}
