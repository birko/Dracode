using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Models.Tasks;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// Which of a Drake's tasks are ready to run (TASK-340, CR-42): dependency resolution across the project's areas,
    /// tasks blocked by a failed dependency and unblocked again, and the order ready tasks start in (priority, fix tasks
    /// first, the fix most work waits on, then the simplest). Built over its Drake, whose tracker it reads and writes.
    /// The cross-area loads are static, so <c>DrakeExecutionService</c> reads the other areas through the same copy.
    /// Not named <c>TaskScheduler</c>: that is <see cref="System.Threading.Tasks.TaskScheduler"/>, which files importing
    /// this namespace call.
    /// </summary>
    public sealed class ReadyTaskScheduler
    {
        private readonly Drake _drake;

        internal ReadyTaskScheduler(Drake drake) => _drake = drake;

        /// <summary>
        /// Gets unassigned tasks that are ready to execute (dependencies met), with the agent type each runs as, sorted.
        /// Also detects and marks tasks blocked by failed dependencies.
        /// </summary>
        /// <returns>List of (TaskRecord, AgentType) tuples for tasks ready to execute</returns>
        public List<(TaskRecord Task, string AgentType)> GetUnassignedTasks()
        {
            var result = new List<(TaskRecord, string)>();
            if (_drake._gate.ReopenFixedTasks().Reopened)
                _drake.SaveTasksToFile();
            var allTasks = _drake._taskTracker.GetAllTasks();
            var doneTasks = allTasks.Where(t => t.Status == TaskStatus.Done).Select(t => t.Task).ToHashSet();

            // Load done tasks from ALL task files in the project directory to check cross-area dependencies
            var projectDoneTasks = LoadDoneTasksFromProject();
            doneTasks.UnionWith(projectDoneTasks);

            // Load failed tasks from ALL task files to detect blocked dependencies
            var failedTasks = LoadFailedTasksFromProject();
            failedTasks.UnionWith(allTasks.Where(t => t.Status == TaskStatus.Failed).Select(t => t.Task));

            foreach (var task in allTasks.Where(t => t.Status == TaskStatus.Unassigned || t.Status == TaskStatus.BlockedByFailure))
            {
                // Check if dependencies are met
                // Uses structured Dependencies property (preferred) or falls back to parsing from description
                var dependenciesMet = true;
                var unmeetDependencies = new List<string>();
                var failedDependencies = new List<string>();

                // Get dependencies from structured property (reliable, no truncation issues)
                // Fall back to parsing from description for backwards compatibility
                var dependencies = task.Dependencies.Count > 0
                    ? task.Dependencies
                    : ParseDependenciesFromDescription(task.Task);

                foreach (var dep in dependencies)
                {
                    // Check if dependency is done (look for [dep] in done task descriptions)
                    var depMet = doneTasks.Any(doneTask =>
                        TaskTags.Is(doneTask, dep));

                    if (depMet)
                    {
                        continue;
                    }

                    // Check if dependency has failed
                    var depFailed = failedTasks.Any(failedTask =>
                        TaskTags.Is(failedTask, dep));

                    if (depFailed)
                    {
                        failedDependencies.Add(dep);
                    }
                    else
                    {
                        unmeetDependencies.Add(dep);
                    }

                    dependenciesMet = false;
                }

                // Mark as blocked if any dependencies have failed
                if (failedDependencies.Count > 0)
                {
                    if (task.Status != TaskStatus.BlockedByFailure)
                    {
                        _drake._logger?.LogWarning(
                            "🟠 Task {TaskId} blocked by failed dependencies: {FailedDeps}",
                            task.Id.ToString()[..Math.Min(8, task.Id.Length)],
                            string.Join(", ", failedDependencies)
                        );
                        _drake._taskTracker.UpdateTask(task, TaskStatus.BlockedByFailure);
                        _drake.SaveTasksToFile();
                    }
                    continue;
                }

                // Blocked, but no dependency has failed any more (done, or sent back to run, e.g. by a finished fix task,
                // TASK-223): it waits as an ordinary task again
                if (task.Status == TaskStatus.BlockedByFailure)
                {
                    _drake._logger?.LogInformation(
                        "✅ Task {TaskId} unblocked - failed dependencies have been resolved",
                        task.Id.ToString()[..Math.Min(8, task.Id.Length)]
                    );
                    _drake._taskTracker.UpdateTask(task, TaskStatus.Unassigned);
                    _drake.SaveTasksToFile();
                }

                if (!dependenciesMet)
                {
                    _drake._logger?.LogDebug(
                        "Task {TaskId} has unmet dependencies: {Dependencies}",
                        task.Id.ToString()[..Math.Min(8, task.Id.Length)],
                        string.Join(", ", unmeetDependencies)
                    );
                    continue;
                }

                // Get agent type from AssignedAgent field (set during task creation)
                // Normalize to ensure valid agent type (handles cases where area names were used)
                var agentType = AgentTypeValidator.Normalize(task.AssignedAgent);

                result.Add((task, agentType));
            }

            // Sort by priority before returning
            return SortTasksByPriority(result);
        }

        /// <summary>
        /// Sorts ready tasks by priority (descending), then by complexity
        /// </summary>
        private List<(TaskRecord Task, string AgentType)> SortTasksByPriority(List<(TaskRecord Task, string AgentType)> tasks)
        {
            var all = _drake._taskTracker.GetAllTasks();
            return tasks
                .OrderByDescending(t => t.Task.Priority)  // Critical > High > Normal > Low
                .ThenByDescending(t => t.Task.FixesTaskId != null)   // fix tasks first within a priority (TASK-223)
                .ThenByDescending(t => _drake._gate.FixImpact(t.Task, all))        // the one most work waits on first
                .ThenBy(t => GetComplexityScore(t.Task))   // Simple tasks first within same priority
                .ToList();
        }

        /// <summary>
        /// Estimates complexity score from task description (lower score = simpler task)
        /// </summary>
        private int GetComplexityScore(TaskRecord task)
        {
            var description = task.Task.ToLower();
            
            // Check for explicit complexity indicators in task description
            if (description.Contains("setup") || description.Contains("create") || description.Contains("add"))
                return 1; // Simple tasks
            if (description.Contains("implement") || description.Contains("build"))
                return 2; // Medium tasks
            if (description.Contains("integrate") || description.Contains("refactor") || description.Contains("optimize"))
                return 3; // Complex tasks
            
            return 2; // Default to medium complexity
        }

        /// <summary>
        /// Parses dependencies from a task description string (backwards compatibility).
        /// Format: "Task name (depends on: dep1, dep2)"
        /// </summary>
        public static List<string> ParseDependenciesFromDescription(string taskDescription)
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                taskDescription, @"\(depends on:\s*([^)]+)\)");

            if (!match.Success)
            {
                return new List<string>();
            }

            return match.Groups[1].Value
                .Split(',')
                .Select(d => d.Trim())
                .Where(d => !string.IsNullOrEmpty(d))
                .ToList();
        }

        /// <summary>
        /// Loads done tasks from all task files in the project directory.
        /// This enables cross-area dependency checking.
        /// </summary>
        private HashSet<string> LoadDoneTasksFromProject() =>
            OtherAreaTaskTexts(_drake._outputMarkdownPath, TaskStatus.Done, _drake._logger, "dependency checking");

        /// <summary>
        /// Loads failed tasks from all task files in the project directory.
        /// This enables detection of cross-area blocked dependencies.
        /// </summary>
        private HashSet<string> LoadFailedTasksFromProject() =>
            OtherAreaTaskTexts(_drake._outputMarkdownPath, TaskStatus.Failed, _drake._logger, "dependency checking");

        /// <summary>The tasks of the project's other areas, read from their task files; one that cannot be read is skipped.</summary>
        internal List<TaskRecord> LoadTasksFromOtherAreas() =>
            TasksOfOtherAreas(Path.GetDirectoryName(_drake._outputMarkdownPath), _drake._outputMarkdownPath, _drake._logger,
                "the answers its tasks pass on");

        /// <summary>
        /// The texts of the tasks in <paramref name="status"/> in the project's other areas: the <c>*-tasks.md</c> files of
        /// the project's <c>tasks</c> folder (./projects/my-project/tasks/backend-tasks.md -> ./projects/my-project/tasks)
        /// other than <paramref name="taskFilePath"/>. Empty when the project or its tasks folder does not exist.
        /// </summary>
        public static HashSet<string> OtherAreaTaskTexts(string taskFilePath, TaskStatus status, ILogger? logger, string purpose)
        {
            var taskFolder = Path.GetDirectoryName(taskFilePath);
            var projectDir = !string.IsNullOrEmpty(taskFolder) ? Path.GetDirectoryName(taskFolder) : null;
            if (string.IsNullOrEmpty(projectDir) || !Directory.Exists(projectDir))
                return new HashSet<string>();
            return TasksOfOtherAreas(Path.Combine(projectDir, "tasks"), taskFilePath, logger, purpose)
                .Where(t => t.Status == status)
                .Select(t => t.Task)
                .ToHashSet();
        }

        /// <summary>
        /// The tasks of every <c>*-tasks.md</c> file in <paramref name="taskDir"/> but <paramref name="ownTaskFile"/>; a file
        /// that cannot be read is logged and skipped, the rest still read. Empty when the folder does not exist.
        /// </summary>
        public static List<TaskRecord> TasksOfOtherAreas(string? taskDir, string ownTaskFile, ILogger? logger, string purpose)
        {
            var tasks = new List<TaskRecord>();
            if (string.IsNullOrEmpty(taskDir) || !Directory.Exists(taskDir))
                return tasks;
            foreach (var taskFile in Directory.GetFiles(taskDir, "*-tasks.md"))
            {
                if (Path.GetFullPath(taskFile) == Path.GetFullPath(ownTaskFile))
                    continue;
                try
                {
                    var tracker = new TaskTracker();
                    tracker.LoadFromFile(taskFile);
                    tasks.AddRange(tracker.GetAllTasks());
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to load tasks from {TaskFile} for {Purpose}", taskFile, purpose);
                }
            }
            return tasks;
        }

        /// <summary>
        /// Checks if this Drake has any tasks ready for execution (unassigned with dependencies met).
        /// Returns false if all unassigned tasks are blocked by unfulfilled dependencies.
        /// </summary>
        /// <returns>True if at least one task is ready to execute, false if all are blocked</returns>
        public bool HasReadyTasks()
        {
            var readyTasks = GetUnassignedTasks();
            return readyTasks.Count > 0;
        }
    }
}
