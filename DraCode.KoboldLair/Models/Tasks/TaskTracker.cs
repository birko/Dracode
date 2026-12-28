using Birko.AI.Models;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Data.Repositories;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Models.Tasks
{
    /// <summary>
    /// Manages task tracking and markdown report generation.
    /// Uses JSON as source of truth for programmatic reading (preserves all data including dependencies).
    /// Markdown is generated for human readability only.
    /// Optionally dual-writes to ITaskRepository (SQLite) when configured.
    /// </summary>
    public class TaskTracker
    {
        private readonly List<TaskRecord> _tasks = new();
        private readonly object _lock = new();

        /// <summary>
        /// Optional database repository for dual-write persistence.
        /// When set, all mutations are written to both JSON files and the database.
        /// </summary>
        public ITaskRepository? Repository { get; set; }

        /// <summary>
        /// Project ID for database writes. Required when Repository is set.
        /// </summary>
        public string? ProjectId { get; set; }

        /// <summary>
        /// Area name for database writes (e.g., "frontend", "backend").
        /// </summary>
        public string? AreaName { get; set; }

        /// <summary>Logs a store write that failed, with the task's id (TASK-293). Optional.</summary>
        public ILogger? Logger { get; set; }

        // The store writes, one after another in the order the changes were made (TASK-293)
        private Task _syncTail = Task.CompletedTask;
        private readonly object _syncLock = new();

        /// <summary>Completes when every store write queued so far has ended.</summary>
        internal Task StoreWritesSettled
        {
            get { lock (_syncLock) return _syncTail; }
        }

        // JSON serialization options
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        // Regex to match markdown table rows: | Task | Agent | Status |
        private static readonly Regex TableRowRegex = new(
            @"^\|\s*(.+?)\s*\|\s*(.+?)\s*\|\s*(.+?)\s*\|$",
            RegexOptions.Compiled);

        // Regex to match status with emoji: "🟡 working" or just "working"
        // Uses \p{So} (Symbol, Other) to match any emoji rather than specific characters
        // This handles encoding differences and various emoji representations
        private static readonly Regex StatusRegex = new(
            @"^(?:\p{So}+\s*)?(\w+)$",
            RegexOptions.Compiled);

        // Regex to extract task ID from task description: [id:abc12345] Task description
        private static readonly Regex TaskIdRegex = new(
            @"^\[id:([a-f0-9-]+)\]\s*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Regex to extract dependencies from task description: (depends on: X, Y)
        private static readonly Regex DependsOnRegex = new(
            @"\(depends on:\s*([^)]+)\)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Add a new task to track.
        /// Dependencies are extracted from the task description if present (depends on: X, Y)
        /// and stored as structured data in the Dependencies property.
        /// </summary>
        /// <param name="task">Task description (may include dependencies clause)</param>
        /// <param name="priority">Task priority (default: Normal)</param>
        /// <param name="dependencies">Optional explicit dependencies (overrides parsed ones)</param>
        public TaskRecord AddTask(string task, TaskPriority priority = TaskPriority.Normal, List<string>? dependencies = null, string? featureId = null)
        {
            lock (_lock)
            {
                // Extract dependencies from task description if not explicitly provided
                var taskDependencies = dependencies ?? ExtractDependencies(task);

                var record = new TaskRecord
                {
                    Task = task,
                    Status = TaskStatus.Unassigned,
                    Priority = priority,
                    Dependencies = taskDependencies,
                    FeatureId = featureId,
                    CreatedAt = DateTime.UtcNow
                };
                _tasks.Add(record);

                // Dual-write to database if configured
                SyncToRepository(record, isNew: true);

                return record;
            }
        }

        /// <summary>
        /// Extracts dependency task IDs from a task description.
        /// Parses "(depends on: frontend-1, frontend-2)" into ["frontend-1", "frontend-2"]
        /// </summary>
        private static List<string> ExtractDependencies(string taskDescription)
        {
            var match = DependsOnRegex.Match(taskDescription);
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
        /// Update the status of a task
        /// </summary>
        public void UpdateTask(TaskRecord task, TaskStatus status, string? assignedAgent = null)
        {
            lock (_lock)
            {
                task.Status = status;
                task.UpdatedAt = DateTime.UtcNow;
                if (assignedAgent != null)
                {
                    task.AssignedAgent = assignedAgent;
                }

                SyncToRepository(task);
            }
        }

        /// <summary>
        /// Gives a task new text and dependencies (TASK-257, a refinement). The text carries the same dependencies in its
        /// "(depends on: …)" clause, which is what a reload reads.
        /// </summary>
        public void Rewrite(TaskRecord task, string text, List<string> dependencies)
        {
            lock (_lock)
            {
                task.Task = text;
                task.Dependencies = dependencies;
                // The rewritten text is what the task asks now: the old description is not looked up again (TASK-268)
                task.Description = "";
                task.UpdatedAt = DateTime.UtcNow;

                SyncToRepository(task);
            }
        }

        /// <summary>
        /// Set a task's priority (TASK-154)
        /// </summary>
        public void SetPriority(TaskRecord task, TaskPriority priority)
        {
            lock (_lock)
            {
                task.Priority = priority;
                task.UpdatedAt = DateTime.UtcNow;

                SyncToRepository(task);
            }
        }

        /// <summary>
        /// Marks a task as failed with <paramref name="errorMessage"/>. Its category (retried or not) comes from
        /// <paramref name="failure"/>, the provider's classification of a failed model call (TASK-129); a failure that is
        /// only text goes through <see cref="Services.ErrorClassifier"/>. A transient one is retried no sooner than its backoff,
        /// counted from this failure (<see cref="RetryBackoff"/>, TASK-352), nor sooner than the provider's Retry-After.
        /// </summary>
        public void SetError(TaskRecord task, string errorMessage, LlmFailure? failure = null,
            Services.ErrorClassifier.ErrorCategory? category = null)
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                task.ErrorMessage = errorMessage;
                task.UpdatedAt = now;

                category ??= failure != null
                    ? (failure.IsTransient ? Services.ErrorClassifier.ErrorCategory.Transient : Services.ErrorClassifier.ErrorCategory.Permanent)
                    : Services.ErrorClassifier.Classify(errorMessage);
                task.ErrorCategory = category.ToString();

                if (category == Services.ErrorClassifier.ErrorCategory.Transient)
                {
                    var wait = RetryBackoff[Math.Min(task.RetryCount, RetryBackoff.Length - 1)];
                    if (failure?.RetryAfter is { } asked && asked > wait)
                        wait = asked;
                    // A longer wait already set by the same failure stands
                    if (task.NextRetryAt is not { } set || set < now + wait)
                        task.NextRetryAt = now + wait;
                }

                SyncToRepository(task);
            }
        }

        /// <summary>How long a task waits after its first failure, then after each retry that failed too.</summary>
        internal static readonly TimeSpan[] RetryBackoff =
        [
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)
        ];

        /// <summary>
        /// Sends a failed task back to run as its next automatic retry (TASK-352): the retry is counted, its error state goes,
        /// and its message says which retry this is and what the failure was.
        /// </summary>
        public void StartRetry(TaskRecord task, int maxRetries)
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                task.RetryCount++;
                task.LastRetryAttempt = now;
                task.Status = TaskStatus.Unassigned;
                task.ErrorMessage = $"Retry {task.RetryCount}/{maxRetries} - Previous error: {task.ErrorMessage}";
                task.ErrorCategory = null;
                task.NextRetryAt = null;
                task.UpdatedAt = now;

                SyncToRepository(task);
            }
        }

        /// <summary>
        /// Clear error state from a task (used when task completes successfully after recovery)
        /// </summary>
        public void ClearError(TaskRecord task)
        {
            lock (_lock)
            {
                task.ErrorMessage = null;
                task.ErrorCategory = null;
                task.NextRetryAt = null;
                task.UpdatedAt = DateTime.UtcNow;

                SyncToRepository(task);
            }
        }

        /// <summary>
        /// Get all tracked tasks
        /// </summary>
        public List<TaskRecord> GetAllTasks()
        {
            lock (_lock)
            {
                return new List<TaskRecord>(_tasks);
            }
        }

        /// <summary>
        /// Get task by ID
        /// </summary>
        public TaskRecord? GetTaskById(string id)
        {
            lock (_lock)
            {
                return _tasks.FirstOrDefault(t => t.Id == id);
            }
        }

        /// <summary>
        /// Generate a markdown table from tracked tasks
        /// </summary>
        public string GenerateMarkdown(string? title = null)
        {
            lock (_lock)
            {
                var sb = new StringBuilder();

                if (!string.IsNullOrEmpty(title))
                {
                    sb.AppendLine($"# {title}");
                    sb.AppendLine();
                }

                sb.AppendLine("## Task Status Report");
                sb.AppendLine();
                sb.AppendLine($"*Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC*");
                sb.AppendLine();
                sb.AppendLine("| Task | Assigned Agent | Status |");
                sb.AppendLine("|------|----------------|--------|");

                foreach (var task in _tasks)
                {
                    // Remove newlines and normalize whitespace for table display
                    var taskNormalized = Regex.Replace(task.Task, @"\s+", " ").Trim();

                    // Prepend task ID for persistence across restarts
                    // Format: [id:abc12345] Task description
                    var taskWithId = $"[id:{task.Id}] {taskNormalized}";

                    // IMPORTANT: Avoid truncating dependency information!
                    // Dependencies are stored as "(depends on: X, Y)" and the closing ) is essential
                    // for the regex parser in GetUnassignedTasks() to work correctly.
                    var taskDisplay = taskWithId;
                    if (taskWithId.Length > 120)
                    {
                        // Check if there's a dependency clause we need to preserve
                        var depsMatch = Regex.Match(taskWithId, @"\(depends on:[^)]+\)");
                        if (depsMatch.Success)
                        {
                            // Extract dependency clause and truncate only the description part
                            var depsClause = depsMatch.Value;
                            var beforeDeps = taskWithId.Substring(0, depsMatch.Index).TrimEnd();

                            // Calculate how much we can show before deps
                            var maxBeforeLen = Math.Max(40, 117 - depsClause.Length);
                            if (beforeDeps.Length > maxBeforeLen)
                            {
                                beforeDeps = beforeDeps.Substring(0, maxBeforeLen - 3) + "...";
                            }
                            taskDisplay = $"{beforeDeps} {depsClause}";
                        }
                        else
                        {
                            // No dependencies, safe to truncate normally
                            taskDisplay = taskWithId.Substring(0, 117) + "...";
                        }
                    }

                    // Escape pipe characters in task description
                    taskDisplay = taskDisplay.Replace("|", "\\|");

                    var agentDisplay = string.IsNullOrEmpty(task.AssignedAgent) 
                        ? "-" 
                        : task.AssignedAgent;

                    var statusDisplay = task.Status.ToString().ToLower();

                    // The lifecycle word, the blocked flag, then the stored word, which the reader takes from the end of
                    // the cell (TASK-210, FEATURE-078 D1): "🟡 in progress · working", "🟠 to do · blocked · blockedbyfailure"
                    var emoji = task.Status switch
                    {
                        TaskStatus.Unassigned => "⚪",
                        TaskStatus.NotInitialized => "🔵",
                        TaskStatus.Working => "🟡",
                        TaskStatus.Done => "🟢",
                        TaskStatus.Failed => "🔴",
                        TaskStatus.BlockedByFailure => "🟠",
                        TaskStatus.AwaitingHumanDecision => "⏸️",
                        TaskStatus.Verify => "🔍",
                        TaskStatus.Cancelled => "⚫",
                        _ => "•"
                    };
                    var state = TaskLifecycle.State(task.Status);
                    var blocked = TaskLifecycle.BlockedReason(task, _tasks) != null ? " · blocked" : "";
                    var statusWithEmoji = state == statusDisplay && blocked.Length == 0
                        ? $"{emoji} {state}"
                        : $"{emoji} {state}{blocked} · {statusDisplay}";

                    // "error" marks a finished task with an error message, and reads back as Done: any other status keeps its
                    // own word, or a parked, failed or blocked task would come back finished (TASK-166)
                    if (!string.IsNullOrEmpty(task.ErrorMessage) && task.Status == TaskStatus.Done)
                    {
                        statusWithEmoji = "🔴 error";
                    }

                    sb.AppendLine($"| {taskDisplay} | {agentDisplay} | {statusWithEmoji} |");
                }

                sb.AppendLine();

                // Add summary statistics
                sb.AppendLine("## Summary");
                sb.AppendLine();
                sb.AppendLine($"- **Total Tasks**: {_tasks.Count}");
                foreach (var (state, label) in new[] { (TaskLifecycle.ToDo, "To do"), (TaskLifecycle.InProgress, "In progress"),
                             (TaskLifecycle.VerifyState, "Verify"), (TaskLifecycle.DoneState, "Done"),
                             (TaskLifecycle.FailedState, "Failed"), (TaskLifecycle.CancelledState, "Cancelled") })
                    sb.AppendLine($"- **{label}**: {_tasks.Count(t => TaskLifecycle.State(t.Status) == state)}");
                sb.AppendLine($"- **Blocked**: {_tasks.Count(t => TaskLifecycle.BlockedReason(t, _tasks) != null)}");
                
                var errorCount = _tasks.Count(t => !string.IsNullOrEmpty(t.ErrorMessage));
                if (errorCount > 0)
                {
                    sb.AppendLine($"- **Errors**: {errorCount}");
                }

                // Add error details if any
                var tasksWithErrors = _tasks.Where(t => !string.IsNullOrEmpty(t.ErrorMessage)).ToList();
                if (tasksWithErrors.Any())
                {
                    sb.AppendLine();
                    sb.AppendLine("## Errors");
                    sb.AppendLine();
                    foreach (var task in tasksWithErrors)
                    {
                        sb.AppendLine($"### Task: {task.Task.Substring(0, Math.Min(50, task.Task.Length))}...");
                        sb.AppendLine($"**Error**: {task.ErrorMessage}");
                        sb.AppendLine();
                    }
                }

                return sb.ToString();
            }
        }

        /// <summary>
        /// Save tasks to file. Saves both JSON (source of truth) and markdown (human readable).
        /// JSON file is saved alongside with .json extension (e.g., frontend-tasks.json)
        /// </summary>
        public void SaveToFile(string filePath, string? title = null)
        {
            // Save JSON (source of truth for programmatic reading)
            var jsonPath = GetJsonPath(filePath);
            SaveToJsonFile(jsonPath);

            // Save markdown (human readable)
            var markdown = GenerateMarkdown(title);
            WriteAtomically(filePath, markdown);
        }

        /// <summary>
        /// Save tasks to file asynchronously. Saves both JSON and markdown.
        /// </summary>
        public async Task SaveToFileAsync(string filePath, string? title = null)
        {
            // Save JSON (source of truth)
            var jsonPath = GetJsonPath(filePath);
            await SaveToJsonFileAsync(jsonPath);

            // Save markdown (human readable)
            var markdown = GenerateMarkdown(title);
            await WriteAtomicallyAsync(filePath, markdown);
        }

        /// <summary>
        /// Saves tasks to a JSON file (structured data, no truncation)
        /// </summary>
        public void SaveToJsonFile(string jsonPath)
        {
            lock (_lock)
            {
                var json = JsonSerializer.Serialize(_tasks, JsonOptions);
                WriteAtomically(jsonPath, json);
            }
        }

        /// <summary>
        /// Saves tasks to a JSON file asynchronously
        /// </summary>
        public async Task SaveToJsonFileAsync(string jsonPath)
        {
            List<TaskRecord> tasksCopy;
            lock (_lock)
            {
                tasksCopy = new List<TaskRecord>(_tasks);
            }
            var json = JsonSerializer.Serialize(tasksCopy, JsonOptions);
            await WriteAtomicallyAsync(jsonPath, json);
        }

        // TASK-291 (CR-18): a temp file swapped in, so a kill mid-write leaves the old file or the new one whole
        private static void WriteAtomically(string path, string content) => Services.AtomicText.Write(path, content);

        private static Task WriteAtomicallyAsync(string path, string content) => Services.AtomicText.WriteAsync(path, content);

        /// <summary>
        /// Whether the task file at <paramref name="markdownPath"/> holds tasks on disk, readable or not (TASK-178): its JSON
        /// is a non-empty list or does not parse, or, with no JSON, its markdown has a table row below a header. A tracker
        /// that loaded nothing from such a file must not save over it.
        /// </summary>
        public static bool FileHoldsTasks(string markdownPath)
        {
            var jsonPath = GetJsonPath(markdownPath);
            if (File.Exists(jsonPath))
            {
                try
                {
                    var tasks = JsonSerializer.Deserialize<List<TaskRecord>>(File.ReadAllText(jsonPath), JsonOptions);
                    return tasks is { Count: > 0 };
                }
                catch (JsonException)
                {
                    return !string.IsNullOrWhiteSpace(File.ReadAllText(jsonPath));
                }
            }

            if (!File.Exists(markdownPath))
                return false;

            var rows = File.ReadLines(markdownPath)
                .Select(l => l.Trim())
                .Where(l => l.StartsWith('|') && !l.Contains("---"))
                .Count();
            return rows > 1;
        }

        /// <summary>
        /// Gets the JSON file path from a markdown file path.
        /// e.g., frontend-tasks.md -> frontend-tasks.json
        /// </summary>
        private static string GetJsonPath(string markdownPath)
        {
            return Path.ChangeExtension(markdownPath, ".json");
        }

        /// <summary>
        /// Clear all tracked tasks
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _tasks.Clear();
            }
        }

        /// <summary>
        /// Reloads the tasks from <paramref name="filePath"/> in place (TASK-292, CR-20): a task already tracked keeps
        /// its <see cref="TaskRecord"/> object, with every stored property taken from the file, so a handler holding it
        /// across an await still changes the tracked task. New tasks are added, tasks no longer in the file are dropped,
        /// in the file's order, all under the lock: the tracker is never empty in between, and a file that cannot be
        /// read leaves it as it was.
        /// </summary>
        public async Task<int> ReloadFromFileAsync(string filePath)
        {
            var fresh = new TaskTracker();
            var count = await fresh.LoadFromFileAsync(filePath);
            MergeFrom(fresh.GetAllTasks());
            return count;
        }

        private static readonly System.Reflection.PropertyInfo[] StoredProperties = typeof(TaskRecord)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .ToArray();

        private void MergeFrom(IReadOnlyList<TaskRecord> loaded)
        {
            lock (_lock)
            {
                var tracked = _tasks.ToDictionary(t => t.Id);
                var merged = new List<TaskRecord>(loaded.Count);
                foreach (var record in loaded)
                {
                    if (tracked.TryGetValue(record.Id, out var existing))
                    {
                        foreach (var property in StoredProperties)
                            property.SetValue(existing, property.GetValue(record));
                        merged.Add(existing);
                    }
                    else
                    {
                        merged.Add(record);
                    }
                }

                _tasks.Clear();
                _tasks.AddRange(merged);
            }
        }

        /// <summary>
        /// Loads tasks from file. Prefers JSON file if it exists (source of truth),
        /// falls back to markdown parsing for backwards compatibility.
        /// </summary>
        /// <param name="filePath">Path to the markdown file</param>
        /// <returns>Number of tasks loaded</returns>
        public int LoadFromFile(string filePath)
        {
            // Prefer JSON file if it exists (source of truth)
            var jsonPath = GetJsonPath(filePath);
            if (File.Exists(jsonPath))
            {
                return LoadFromJsonFile(jsonPath);
            }

            // Fall back to markdown parsing for backwards compatibility
            if (!File.Exists(filePath))
            {
                return 0;
            }

            var content = File.ReadAllTextAsync(filePath).GetAwaiter().GetResult();
            return LoadFromMarkdown(content);
        }

        /// <summary>
        /// Loads tasks from file asynchronously. Prefers JSON if available.
        /// </summary>
        /// <param name="filePath">Path to the markdown file</param>
        /// <returns>Number of tasks loaded</returns>
        public async Task<int> LoadFromFileAsync(string filePath)
        {
            // Prefer JSON file if it exists
            var jsonPath = GetJsonPath(filePath);
            if (File.Exists(jsonPath))
            {
                return await LoadFromJsonFileAsync(jsonPath);
            }

            // Fall back to markdown
            if (!File.Exists(filePath))
            {
                return 0;
            }

            var content = await File.ReadAllTextAsync(filePath);
            return LoadFromMarkdown(content);
        }

        /// <summary>
        /// Loads tasks from a JSON file (preferred method, no data loss)
        /// </summary>
        /// <exception cref="TaskFileUnreadableException">The file is empty or does not parse.</exception>
        public int LoadFromJsonFile(string jsonPath)
        {
            if (!File.Exists(jsonPath))
            {
                return 0;
            }

            var json = File.ReadAllTextAsync(jsonPath).GetAwaiter().GetResult();
            return LoadFromJsonOrThrow(json, jsonPath);
        }

        /// <summary>
        /// Loads tasks from a JSON file asynchronously
        /// </summary>
        /// <exception cref="TaskFileUnreadableException">The file is empty or does not parse.</exception>
        public async Task<int> LoadFromJsonFileAsync(string jsonPath)
        {
            if (!File.Exists(jsonPath))
            {
                return 0;
            }

            var json = await File.ReadAllTextAsync(jsonPath);
            return LoadFromJsonOrThrow(json, jsonPath);
        }

        // TASK-291 (CR-18): a file that holds no readable list is an error, never zero tasks. A save always writes a
        // list ("[]" at the least), so an empty file is a cut-off write too.
        private int LoadFromJsonOrThrow(string json, string jsonPath)
        {
            List<TaskRecord>? tasks;
            try
            {
                tasks = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<List<TaskRecord>>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new TaskFileUnreadableException(jsonPath, ex);
            }

            if (tasks == null)
            {
                throw new TaskFileUnreadableException(jsonPath);
            }

            lock (_lock)
            {
                _tasks.Clear();
                _tasks.AddRange(tasks);
                return tasks.Count;
            }
        }

        /// <summary>
        /// Loads tasks from JSON content
        /// </summary>
        public int LoadFromJson(string json)
        {
            lock (_lock)
            {
                try
                {
                    var tasks = JsonSerializer.Deserialize<List<TaskRecord>>(json, JsonOptions);
                    if (tasks == null)
                    {
                        return 0;
                    }

                    _tasks.Clear();
                    _tasks.AddRange(tasks);
                    return tasks.Count;
                }
                catch (JsonException)
                {
                    return 0;
                }
            }
        }

        /// <summary>
        /// Loads tasks from markdown content, restoring task state.
        /// Parses the markdown table format generated by GenerateMarkdown().
        /// </summary>
        /// <param name="markdown">Markdown content to parse</param>
        /// <returns>Number of tasks loaded</returns>
        public int LoadFromMarkdown(string markdown)
        {
            lock (_lock)
            {
                var lines = markdown.Split('\n');
                var tasksLoaded = 0;
                var inTable = false;
                var headerPassed = false;

                foreach (var rawLine in lines)
                {
                    var line = rawLine.Trim();

                    // Detect table start (header row)
                    if (line.StartsWith("| Task |") || line.StartsWith("|Task|"))
                    {
                        inTable = true;
                        headerPassed = false;
                        continue;
                    }

                    // Skip separator row (|------|...)
                    if (inTable && line.StartsWith("|") && line.Contains("---"))
                    {
                        headerPassed = true;
                        continue;
                    }

                    // End of table detection
                    if (inTable && headerPassed && !line.StartsWith("|"))
                    {
                        inTable = false;
                        continue;
                    }

                    // Parse data rows
                    if (inTable && headerPassed && line.StartsWith("|"))
                    {
                        var task = ParseTableRow(line);
                        if (task != null)
                        {
                            _tasks.Add(task);
                            tasksLoaded++;
                        }
                    }
                }

                return tasksLoaded;
            }
        }

        /// <summary>
        /// Parses a single markdown table row into a TaskRecord
        /// </summary>
        private TaskRecord? ParseTableRow(string line)
        {
            var match = TableRowRegex.Match(line);
            if (!match.Success)
            {
                return null;
            }

            var taskDescription = match.Groups[1].Value.Trim();
            var agentString = match.Groups[2].Value.Trim();
            var statusString = match.Groups[3].Value.Trim();

            // Skip if task is empty or this looks like a header
            if (string.IsNullOrWhiteSpace(taskDescription) ||
                taskDescription.Equals("Task", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Unescape pipe characters
            taskDescription = taskDescription.Replace("\\|", "|");

            // Extract task ID if present in format [id:xxx]
            string? taskId = null;
            var idMatch = TaskIdRegex.Match(taskDescription);
            if (idMatch.Success)
            {
                taskId = idMatch.Groups[1].Value;
                // Remove the ID prefix from the task description
                taskDescription = taskDescription.Substring(idMatch.Length).Trim();
            }

            // Parse agent (handle "-" as empty)
            var assignedAgent = agentString == "-" ? string.Empty : agentString;

            // Parse status
            var status = ParseStatus(statusString);

            // Check for error status
            string? errorMessage = null;
            if (statusString.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Task had error (details lost during reload)";
            }

            // Extract dependencies from task description for structured storage
            var dependencies = ExtractDependencies(taskDescription);

            var record = new TaskRecord
            {
                Task = taskDescription,
                AssignedAgent = assignedAgent,
                Status = status,
                ErrorMessage = errorMessage,
                Dependencies = dependencies,
                CreatedAt = DateTime.UtcNow // Original creation time is not preserved
            };

            // Restore the original task ID if it was persisted
            if (!string.IsNullOrEmpty(taskId))
            {
                record.Id = taskId;
            }

            return record;
        }

        /// <summary>
        /// Parses a status string (with optional emoji) into TaskStatus
        /// </summary>
        private static TaskStatus ParseStatus(string statusString)
        {
            // Extract the status word - try regex first, fallback to simple extraction
            string statusWord;
            var match = StatusRegex.Match(statusString);
            if (match.Success && match.Groups[1].Success)
            {
                statusWord = match.Groups[1].Value;
            }
            else
            {
                // Fallback: extract last word (status keyword) from string
                // Handles cases like "🟡 working" where emoji regex might not match
                var parts = statusString.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                statusWord = parts.Length > 0 ? parts[^1] : statusString;
            }

            // Errors are considered "done" but with error message
            if (statusWord.Equals("error", StringComparison.OrdinalIgnoreCase))
                return TaskStatus.Done;

            // The writer's words are the enum names in lower case, so every status reads back, a new one included
            // (TASK-166: a failed or blocked task once fell through to Unassigned and ran again)
            return Enum.TryParse<TaskStatus>(statusWord, ignoreCase: true, out var status) && Enum.IsDefined(status)
                ? status
                : TaskStatus.Unassigned; // Default for unknown status
        }

        /// <summary>
        /// Gets the count of tasks by status
        /// </summary>
        public Dictionary<TaskStatus, int> GetStatusCounts()
        {
            lock (_lock)
            {
                return _tasks
                    .GroupBy(t => t.Status)
                    .ToDictionary(g => g.Key, g => g.Count());
            }
        }

        #region Database Dual-Write

        /// <summary>
        /// Loads tasks from the database repository instead of files.
        /// Returns the number of tasks loaded, or -1 if repository is not configured.
        /// </summary>
        public async Task<int> LoadFromRepositoryAsync()
        {
            if (Repository == null || string.IsNullOrEmpty(ProjectId) || string.IsNullOrEmpty(AreaName))
                return -1;

            var tasks = await Repository.GetByProjectAndAreaAsync(ProjectId, AreaName);
            lock (_lock)
            {
                _tasks.Clear();
                _tasks.AddRange(tasks);
            }
            return tasks.Count;
        }

        /// <summary>
        /// Adds every task this tracker holds that the repository does not have yet (TASK-091). Tasks loaded
        /// from a file never pass through <see cref="AddTask"/>, so without this they reach the database only
        /// as updates to rows that do not exist. Idempotent; returns the number of rows added, or -1 when no
        /// repository is configured.
        /// </summary>
        public async Task<int> EnsureInRepositoryAsync()
        {
            if (Repository == null || string.IsNullOrEmpty(ProjectId) || string.IsNullOrEmpty(AreaName))
                return -1;

            var added = 0;
            foreach (var task in GetAllTasks())
            {
                if (await Repository.GetByIdAsync(task.Id) != null)
                    continue;
                await Repository.AddTaskAsync(ProjectId, AreaName, task);
                added++;
            }
            return added;
        }

        /// <summary>
        /// Writes a task's change to the store copy, without the caller waiting (the tracker and its file are what Drake
        /// works from, TASK-153). TASK-293 (CR-23): the record is copied as it is now and the write queued behind this
        /// tracker's earlier ones, so a task's changes reach the store in the order they were made; each used to start
        /// its own unordered write of the live record, and two quick changes could leave the older one stored. A failed
        /// write is logged with the task's id and does not stop the writes behind it.
        /// </summary>
        private void SyncToRepository(TaskRecord task, bool isNew = false)
        {
            if (Repository is not { } repository || ProjectId is not { Length: > 0 } projectId
                || AreaName is not { Length: > 0 } areaName)
                return;

            var copy = JsonSerializer.Deserialize<TaskRecord>(JsonSerializer.Serialize(task, JsonOptions), JsonOptions)!;
            lock (_syncLock)
            {
                _syncTail = _syncTail.ContinueWith(async _ =>
                {
                    try
                    {
                        if (isNew)
                            await repository.AddTaskAsync(projectId, areaName, copy);
                        else
                            await repository.UpdateTaskAsync(copy);
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogWarning(ex, "Could not write task {TaskId} to the task store; its file holds the change",
                            copy.Id);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            }
        }

        #endregion
    }
}
