using Birko.AI.Orchestration.Models;
using System.Security.Cryptography;
using Birko.AI.Models;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Birko.AI;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Service for managing Kobold implementation plans.
    /// Handles persistence of plans to both JSON (for machine reading) and Markdown (for human reading).
    /// Plans are stored in {ProjectOutputPath}/kobold-plans/ with human-readable filenames.
    /// Features debounced writes to reduce I/O during parallel Kobold execution.
    /// </summary>
    public class KoboldPlanService : IDisposable
    {
        private readonly string _projectsPath;
        private readonly IProjectRepository? _projectRepository;
        private readonly SqlPlanRepository? _planRepository;
        private readonly ILogger<KoboldPlanService>? _logger;
        private readonly JsonSerializerOptions _jsonOptions;
        private readonly SemaphoreSlim _indexLock = new SemaphoreSlim(1, 1);

        // Debouncing state: keyed by plan identifier (projectId_taskId)
        private readonly Dictionary<string, PlanSaveQueue> _saveQueues = new();
        private readonly object _saveQueuesLock = new();

        private const string IndexFileName = "plan-index.json";
        private const int MaxFilenameDescriptionLength = 40;
        private const int DefaultDebounceIntervalMs = 2500; // 2.5 seconds to coalesce rapid updates
        private readonly int _debounceIntervalMs;

        public KoboldPlanService(
            string projectsPath,
            ILogger<KoboldPlanService>? logger = null,
            IProjectRepository? projectRepository = null,
            int debounceIntervalMs = DefaultDebounceIntervalMs,
            SqlPlanRepository? planRepository = null)
        {
            _projectsPath = projectsPath;
            _projectRepository = projectRepository;
            _planRepository = planRepository;
            _logger = logger;
            _debounceIntervalMs = debounceIntervalMs;
            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true
            };
        }

        /// <summary>
        /// Gets the project output path by resolving project ID through the repository.
        /// Throws an exception if the repository is not available or the project cannot be found.
        /// Ensures the returned path is absolute by combining relative paths with _projectsPath.
        /// </summary>
        private string GetProjectOutputPath(string projectId)
        {
            if (_projectRepository == null)
            {
                throw new InvalidOperationException(
                    $"Cannot resolve project output path for project '{projectId}': ProjectRepository is not configured. " +
                    "KoboldPlanService requires a ProjectRepository to function correctly.");
            }

            var project = _projectRepository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException(
                    $"Cannot resolve project output path: Project '{projectId}' not found in repository. " +
                    "Ensure the project is registered before creating plans.");
            }

            if (string.IsNullOrEmpty(project.Paths.Output))
            {
                throw new InvalidOperationException(
                    $"Cannot resolve project output path: Project '{projectId}' (Name: '{project.Name}') has no output path configured. " +
                    "Ensure the project is properly initialized.");
            }

            var outputPath = project.Paths.Output;
            // Handle relative paths by combining with projectsPath
            if (!Path.IsPathRooted(outputPath))
            {
                outputPath = Path.Combine(_projectsPath, outputPath);
            }
            return Path.GetFullPath(outputPath);
        }

        /// <summary>
        /// Gets the plans directory for a project
        /// </summary>
        private string GetPlansDirectory(string projectId)
        {
            var outputPath = GetProjectOutputPath(projectId);
            return Path.Combine(outputPath, "kobold-plans");
        }

        /// <summary>
        /// Gets the plan index file path for a project
        /// </summary>
        private string GetPlanIndexPath(string projectId)
        {
            return Path.Combine(GetPlansDirectory(projectId), IndexFileName);
        }

        /// <summary>
        /// Generates a human-readable filename from a task description.
        /// Format: {sanitized-description}-{4char-hash}
        /// Example: "[frontend-1] Create user auth" -> "frontend-1-create-user-auth-a7f3"
        /// </summary>
        public static string GeneratePlanFilename(string taskDescription, string taskId)
        {
            // Extract meaningful words from task description
            var cleaned = taskDescription;

            // Remove markdown formatting
            cleaned = Regex.Replace(cleaned, @"\*\*|\*|__|_|`", "");

            // Extract content from brackets like [frontend-1]
            var bracketMatch = Regex.Match(cleaned, @"^\[([^\]]+)\]");
            var prefix = bracketMatch.Success ? bracketMatch.Groups[1].Value : "";
            if (bracketMatch.Success)
            {
                cleaned = cleaned[(bracketMatch.Index + bracketMatch.Length)..].Trim();
            }

            // Remove common prefixes like "Task:", "Implement:", etc.
            cleaned = Regex.Replace(cleaned, @"^(Task|Implement|Create|Add|Fix|Update|Build|Setup|Configure):\s*", "", RegexOptions.IgnoreCase);

            // Keep only alphanumeric, spaces, and hyphens
            cleaned = Regex.Replace(cleaned, @"[^a-zA-Z0-9\s-]", " ");

            // Split into words
            var words = cleaned.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);

            // Build filename with max length
            var result = new StringBuilder();
            if (!string.IsNullOrEmpty(prefix))
            {
                result.Append(SanitizeForFilename(prefix));
            }

            var currentLength = result.Length;
            foreach (var word in words)
            {
                var sanitized = SanitizeForFilename(word);
                if (string.IsNullOrEmpty(sanitized)) continue;

                // Check if adding this word would exceed max length
                var separator = result.Length > 0 ? "-" : "";
                if (currentLength + separator.Length + sanitized.Length > MaxFilenameDescriptionLength)
                {
                    break;
                }

                result.Append(separator);
                result.Append(sanitized);
                currentLength = result.Length;
            }

            // Generate 4-character hash from taskId for uniqueness
            var hash = GenerateShortHash(taskId);

            // Combine: description-hash
            var filename = result.Length > 0
                ? $"{result}-{hash}"
                : hash; // Fallback to just hash if description is empty

            return filename.ToLowerInvariant();
        }

        /// <summary>
        /// Sanitizes a string for use in a filename
        /// </summary>
        private static string SanitizeForFilename(string input)
        {
            // Remove invalid filename characters and convert to lowercase
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("", input.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            
            // Replace spaces and multiple hyphens with single hyphen
            sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"\s+", "-");
            sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"-+", "-");
            
            return sanitized.Trim('-').ToLowerInvariant();
        }

        /// <summary>
        /// Generates a 4-character hash from a string (typically taskId)
        /// </summary>
        private static string GenerateShortHash(string input)
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            var hash = MD5.HashData(bytes);
            return Convert.ToHexString(hash)[..4].ToLowerInvariant();
        }

        /// <summary>
        /// Loads the plan index for a project with file locking to prevent concurrent access issues
        /// </summary>
        private async Task<Dictionary<string, string>> LoadPlanIndexAsync(string projectId)
        {
            await _indexLock.WaitAsync();
            try
            {
                return await ReadPlanIndexAsync(projectId);
            }
            finally
            {
                _indexLock.Release();
            }
        }

        /// <summary>Reads the index; the caller holds <see cref="_indexLock"/>.</summary>
        private async Task<Dictionary<string, string>> ReadPlanIndexAsync(string projectId)
        {
            var indexPath = GetPlanIndexPath(projectId);

            if (!File.Exists(indexPath))
            {
                return new Dictionary<string, string>();
            }

            try
            {
                var json = await File.ReadAllTextAsync(indexPath);
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json, _jsonOptions)
                    ?? new Dictionary<string, string>();
            }
            catch (Exception ex)
            {
                // Never "no plans" (TASK-314): the next save writes the index back, and an empty one would lose every
                // other task's entry, and with it the lookup of its conversation checkpoint
                _logger?.LogWarning(ex, "Plan index {Path} is unreadable; rebuilding it from the plan files", indexPath);
                return RebuildPlanIndex(Path.GetDirectoryName(indexPath)!);
            }
        }

        /// <summary>
        /// The index read from the plan files themselves (TASK-314): each <c>{name}-plan.json</c> carries its task id. A
        /// file that does not read is left out, and logged.
        /// </summary>
        private Dictionary<string, string> RebuildPlanIndex(string plansDirectory)
        {
            var index = new Dictionary<string, string>();
            foreach (var file in Directory.EnumerateFiles(plansDirectory, "*-plan.json"))
            {
                try
                {
                    var plan = LegacyPlanJson.Deserialize(File.ReadAllText(file), _jsonOptions);
                    if (!string.IsNullOrEmpty(plan?.TaskId))
                        index[plan.TaskId] = Path.GetFileName(file)[..^"-plan.json".Length];
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Plan file {Path} is unreadable; left out of the rebuilt index", file);
                }
            }
            return index;
        }

        /// <summary>
        /// Changes the plan index of a project: read, changed and written under one lock, so tasks saving their plans at the
        /// same time keep each other's entries (TASK-403)
        /// </summary>
        private async Task UpdatePlanIndexAsync(string projectId, Action<Dictionary<string, string>> change)
        {
            await _indexLock.WaitAsync();
            try
            {
                var index = await ReadPlanIndexAsync(projectId);
                change(index);
                await AtomicText.WriteAsync(GetPlanIndexPath(projectId), JsonSerializer.Serialize(index, _jsonOptions));
            }
            finally
            {
                _indexLock.Release();
            }
        }

        /// <summary>
        /// Gets the JSON file path for a plan using human-readable filename
        /// </summary>
        private string GetPlanJsonPath(string projectId, string planFilename)
        {
            return Path.Combine(GetPlansDirectory(projectId), $"{planFilename}-plan.json");
        }

        /// <summary>
        /// Gets the Markdown file path for a plan using human-readable filename
        /// </summary>
        private string GetPlanMarkdownPath(string projectId, string planFilename)
        {
            return Path.Combine(GetPlansDirectory(projectId), $"{planFilename}-plan.md");
        }

        /// <summary>
        /// Saves a plan to disk (both JSON and Markdown). A parallel batch's copy (<see cref="KoboldImplementationPlan.BatchSteps"/>)
        /// is merged into the stored plan instead (<see cref="SaveBatchCopyAsync"/>).
        /// </summary>
        public async Task SavePlanAsync(KoboldImplementationPlan plan)
        {
            if (string.IsNullOrEmpty(plan.ProjectId) || string.IsNullOrEmpty(plan.TaskId))
            {
                throw new ArgumentException("Plan must have ProjectId and TaskId set");
            }

            // A plan queued earlier must not be written over this one when its debounce ends (TASK-267)
            if (plan.BatchSteps == null && QueueFor(plan.ProjectId, plan.TaskId) is { } queued)
                queued.Supersede(plan);

            await SaveNowAsync(plan);
        }

        /// <summary>Writes a plan now: a batch copy merged, any other whole. The queue's own writes come through here.</summary>
        private async Task SaveNowAsync(KoboldImplementationPlan plan)
        {
            if (plan.BatchSteps != null)
            {
                await SaveBatchCopyAsync(plan);
                return;
            }

            await SaveWholePlanAsync(plan);
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _batchSaveLocks = new();

        /// <summary>
        /// Saves a parallel batch's copy of a plan by merging it into the stored plan (TASK-171, FEATURE-028 D10): the
        /// copy's own steps, the log entries the stored plan lacks, its step assignments, and a failure. The batches of
        /// a task each hold a copy loaded before any of them ran, so writing a copy whole would drop what its siblings
        /// saved meanwhile — their finished steps and a question's log entry. TASK-303: the copy's reflections and
        /// escalations are merged too (a batch's escalation was never on the plan), and the stored plan is marked
        /// Completed once every one of its steps succeeded, which no single copy ever sees.
        /// </summary>
        private async Task SaveBatchCopyAsync(KoboldImplementationPlan copy)
        {
            var gate = _batchSaveLocks.GetOrAdd(GetPlanKey(copy.ProjectId!, copy.TaskId!), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                var stored = await LoadPlanAsync(copy.ProjectId!, copy.TaskId!);
                if (stored == null || stored.Steps.Count != copy.Steps.Count)
                {
                    await SaveWholePlanAsync(copy);
                    return;
                }

                foreach (var i in copy.BatchSteps!.Where(i => i >= 0 && i < stored.Steps.Count))
                    stored.Steps[i] = copy.Steps[i];

                var known = stored.ExecutionLog.Select(e => (e.Timestamp, e.Message)).ToHashSet();
                stored.ExecutionLog = stored.ExecutionLog
                    .Concat(copy.ExecutionLog.Where(e => !known.Contains((e.Timestamp, e.Message))))
                    .OrderBy(e => e.Timestamp)
                    .ToList();

                foreach (var (worker, steps) in copy.AssignedStepIndices)
                    stored.AssignedStepIndices[worker] = steps;

                var heard = stored.Reflections.Select(r => (r.StepIndex, r.Iteration, r.Timestamp)).ToHashSet();
                stored.Reflections.AddRange(copy.Reflections.Where(r => !heard.Contains((r.StepIndex, r.Iteration, r.Timestamp))));
                var raised = stored.Escalations.Select(e => e.Id).ToHashSet();
                stored.Escalations.AddRange(copy.Escalations.Where(e => !raised.Contains(e.Id)));

                if (copy.Status == PlanStatus.Failed)
                {
                    stored.Status = PlanStatus.Failed;
                    stored.ErrorMessage = copy.ErrorMessage;
                }
                else if (stored.Status is not (PlanStatus.Completed or PlanStatus.Failed))
                {
                    stored.Status = copy.Status;
                    if (stored.Steps.Count > 0 && stored.Steps.All(RunOutcomePolicy.Succeeded))
                        stored.MarkCompleted();
                }

                var next = stored.Steps.FindIndex(s => s.Status is not (StepStatus.Completed or StepStatus.Skipped or StepStatus.Failed));
                stored.CurrentStepIndex = next < 0 ? stored.Steps.Count : next;

                await SaveWholePlanAsync(stored);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task SaveWholePlanAsync(KoboldImplementationPlan plan)
        {
            var plansDir = GetPlansDirectory(plan.ProjectId);
            Directory.CreateDirectory(plansDir);

            plan.UpdatedAt = DateTime.UtcNow;

            // Generate human-readable filename if not already set
            if (string.IsNullOrEmpty(plan.PlanFilename))
            {
                plan.PlanFilename = GeneratePlanFilename(plan.TaskDescription, plan.TaskId);
            }

            // Immediate atomic write to SQLite (no debounce, no race), after the filename and time are set so the stored
            // copy carries them (TASK-267: every Drake now saves here)
            if (_planRepository != null)
            {
                try
                {
                    await _planRepository.SavePlanAsync(plan);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to persist plan to SQLite for task {TaskId}", plan.TaskId);
                }
            }

            // Save JSON with human-readable filename
            var jsonPath = GetPlanJsonPath(plan.ProjectId, plan.PlanFilename);
            var json = JsonSerializer.Serialize(plan, _jsonOptions);
            await AtomicText.WriteAsync(jsonPath, json);

            // Save Markdown with human-readable filename
            var mdPath = GetPlanMarkdownPath(plan.ProjectId, plan.PlanFilename);
            var markdown = GeneratePlanMarkdown(plan);
            await AtomicText.WriteAsync(mdPath, markdown);

            // Update index
            await UpdatePlanIndexAsync(plan.ProjectId, index => index[plan.TaskId] = plan.PlanFilename);

            _logger?.LogDebug("Saved plan '{PlanFilename}' for task {TaskId} in project {ProjectId}",
                plan.PlanFilename, plan.TaskId[..Math.Min(8, plan.TaskId.Length)], plan.ProjectId);
        }

        /// <summary>
        /// Loads a plan from disk
        /// </summary>
        public async Task<KoboldImplementationPlan?> LoadPlanAsync(string projectId, string taskId)
        {
            // A plan still waiting in its save queue is newer than anything stored (TASK-267: a reopened task's next run
            // read the finished plan while its revision waited to be written)
            if (QueueFor(projectId, taskId)?.Pending is { } pending)
                return pending;

            // Try SQLite first (most up-to-date, no debounce delay)
            if (_planRepository != null)
            {
                try
                {
                    var dbPlan = await _planRepository.LoadPlanAsync(projectId, taskId);
                    if (dbPlan != null)
                    {
                        _logger?.LogDebug("Loaded plan for task {TaskId} from SQLite",
                            taskId[..Math.Min(8, taskId.Length)]);
                        return dbPlan;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to load plan from SQLite for task {TaskId}, falling back to file", taskId);
                }
            }

            // Fallback to file-based loading
            var index = await LoadPlanIndexAsync(projectId);

            if (!index.TryGetValue(taskId, out var planFilename))
            {
                return null;
            }

            var jsonPath = GetPlanJsonPath(projectId, planFilename);
            if (!File.Exists(jsonPath))
            {
                return null;
            }

            try
            {
                var json = await File.ReadAllTextAsync(jsonPath);
                var plan = LegacyPlanJson.Deserialize(json, _jsonOptions);

                if (plan != null)
                {
                    _logger?.LogDebug("Loaded plan for task {TaskId} from {Path}",
                        taskId[..Math.Min(8, taskId.Length)], jsonPath);
                }

                return plan;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to load plan from {Path}", jsonPath);
                return null;
            }
        }

        /// <summary>
        /// Checks if a plan exists for the given project and task
        /// </summary>
        public async Task<bool> PlanExistsAsync(string projectId, string taskId)
        {
            var index = await LoadPlanIndexAsync(projectId);
            if (index.TryGetValue(taskId, out var planFilename))
            {
                var jsonPath = GetPlanJsonPath(projectId, planFilename);
                return File.Exists(jsonPath);
            }
            
            return false;
        }

        /// <summary>
        /// Deletes a plan from disk
        /// </summary>
        public async Task DeletePlanAsync(string projectId, string taskId)
        {
            // Check index for human-readable filename
            var index = await LoadPlanIndexAsync(projectId);

            if (index.TryGetValue(taskId, out var planFilename))
            {
                var jsonPath = GetPlanJsonPath(projectId, planFilename);
                var mdPath = GetPlanMarkdownPath(projectId, planFilename);

                if (File.Exists(jsonPath)) await Task.Run(() => File.Delete(jsonPath));
                if (File.Exists(mdPath)) await Task.Run(() => File.Delete(mdPath));

                // Remove from index
                await UpdatePlanIndexAsync(projectId, entries => entries.Remove(taskId));
            }

            _logger?.LogDebug("Deleted plan for task {TaskId} in project {ProjectId}",
                taskId[..Math.Min(8, taskId.Length)], projectId);
        }

        /// <summary>
        /// Gets all plans for a project
        /// </summary>
        public async Task<List<KoboldImplementationPlan>> GetPlansForProjectAsync(string projectId)
        {
            var plansDir = GetPlansDirectory(projectId);
            var plans = new List<KoboldImplementationPlan>();

            if (!Directory.Exists(plansDir))
            {
                return plans;
            }

            foreach (var jsonFile in Directory.GetFiles(plansDir, "*-plan.json"))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(jsonFile);
                    var plan = LegacyPlanJson.Deserialize(json, _jsonOptions);
                    if (plan != null)
                    {
                        plans.Add(plan);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to load plan from {Path}", jsonFile);
                }
            }

            return plans.OrderByDescending(p => p.UpdatedAt).ToList();
        }

        /// <summary>
        /// Generates a human-readable Markdown representation of the plan
        /// </summary>
        public string GeneratePlanMarkdown(KoboldImplementationPlan plan)
        {
            var sb = new StringBuilder();

            // Header
            var taskTitle = plan.TaskDescription.Length > 60
                ? plan.TaskDescription[..60] + "..."
                : plan.TaskDescription;
            sb.AppendLine($"# Implementation Plan: {taskTitle}");
            sb.AppendLine();

            // Metadata
            sb.AppendLine($"**Task ID:** `{plan.TaskId}`");
            sb.AppendLine($"**Project:** {plan.ProjectId}");
            if (!string.IsNullOrEmpty(plan.PlanFilename))
            {
                sb.AppendLine($"**Plan File:** `{plan.PlanFilename}`");
            }
            sb.AppendLine($"**Created:** {plan.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"**Updated:** {plan.UpdatedAt:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"**Status:** {GetStatusEmoji(plan.Status)} {plan.Status}");
            sb.AppendLine($"**Progress:** {plan.CompletedStepsCount}/{plan.Steps.Count} steps ({plan.ProgressPercentage}%)");
            sb.AppendLine();

            if (!string.IsNullOrEmpty(plan.ErrorMessage))
            {
                sb.AppendLine($"> **Error:** {plan.ErrorMessage}");
                sb.AppendLine();
            }

            // Task description
            sb.AppendLine("## Task Description");
            sb.AppendLine();
            sb.AppendLine(plan.TaskDescription);
            sb.AppendLine();

            // Steps summary table
            sb.AppendLine("## Steps Overview");
            sb.AppendLine();
            sb.AppendLine("| # | Step | Status | Files |");
            sb.AppendLine("|---|------|--------|-------|");

            foreach (var step in plan.Steps)
            {
                var statusIcon = GetStepStatusIcon(step.Status);
                var files = new List<string>();
                files.AddRange(step.FilesToCreate.Select(f => $"+{f}"));
                files.AddRange(step.FilesToModify.Select(f => $"~{f}"));
                var filesStr = files.Count > 0 ? string.Join(", ", files.Take(3)) : "-";
                if (files.Count > 3) filesStr += $" (+{files.Count - 3})";

                sb.AppendLine($"| {step.Index} | {step.Title} | {statusIcon} {step.Status} | {filesStr} |");
            }

            sb.AppendLine();

            // Step details
            sb.AppendLine("## Step Details");
            sb.AppendLine();

            foreach (var step in plan.Steps)
            {
                var statusIcon = GetStepStatusIcon(step.Status);
                sb.AppendLine($"### Step {step.Index}: {step.Title}");
                sb.AppendLine();
                sb.AppendLine($"**Status:** {statusIcon} {step.Status}");

                if (step.StartedAt.HasValue)
                {
                    sb.AppendLine($"**Started:** {step.StartedAt:HH:mm:ss}");
                }

                if (step.CompletedAt.HasValue)
                {
                    sb.AppendLine($"**Completed:** {step.CompletedAt:HH:mm:ss}");
                }

                sb.AppendLine();

                if (step.FilesToCreate.Count > 0)
                {
                    sb.AppendLine("**Files to create:**");
                    foreach (var file in step.FilesToCreate)
                    {
                        sb.AppendLine($"- `{file}`");
                    }
                    sb.AppendLine();
                }

                if (step.FilesToModify.Count > 0)
                {
                    sb.AppendLine("**Files to modify:**");
                    foreach (var file in step.FilesToModify)
                    {
                        sb.AppendLine($"- `{file}`");
                    }
                    sb.AppendLine();
                }

                sb.AppendLine("**Description:**");
                sb.AppendLine();
                sb.AppendLine(step.Description);
                sb.AppendLine();

                if (!string.IsNullOrEmpty(step.Output))
                {
                    sb.AppendLine("**Output:**");
                    sb.AppendLine();
                    sb.AppendLine("```");
                    sb.AppendLine(step.Output);
                    sb.AppendLine("```");
                    sb.AppendLine();
                }

                sb.AppendLine("---");
                sb.AppendLine();
            }

            // Execution log
            if (plan.ExecutionLog.Count > 0)
            {
                sb.AppendLine("## Execution Log");
                sb.AppendLine();
                foreach (var entry in plan.ExecutionLog.TakeLast(20))
                {
                    sb.AppendLine($"- [{entry.Timestamp:HH:mm:ss}] {entry.Message}");
                }
                if (plan.ExecutionLog.Count > 20)
                {
                    sb.AppendLine($"- ... ({plan.ExecutionLog.Count - 20} earlier entries omitted)");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string GetStatusEmoji(PlanStatus status) => status switch
        {
            PlanStatus.Created => "🔄",
            PlanStatus.Ready => "✅",
            PlanStatus.InProgress => "⚡",
            PlanStatus.Completed => "🎉",
            PlanStatus.Failed => "❌",
            _ => "❓"
        };

        private static string GetStepStatusIcon(StepStatus status) => status switch
        {
            StepStatus.Pending => "⏳",
            StepStatus.InProgress => "▶️",
            StepStatus.Completed => "✅",
            StepStatus.Skipped => "⏭️",
            StepStatus.Failed => "❌",
            _ => "❓"
        };

        /// <summary>
        /// Gets the conversation checkpoint file path for a plan
        /// </summary>
        private string GetCheckpointPath(string projectId, string planFilename)
        {
            return Path.Combine(GetPlansDirectory(projectId), $"{planFilename}-context.json");
        }

        /// <summary>The most messages a checkpoint keeps.</summary>
        public const int MaxCheckpointMessages = 50;

        /// <summary>
        /// Saves a conversation checkpoint for a plan (TASK-133): trimmed to <see cref="MaxCheckpointMessages"/> by
        /// Birko's <c>ConversationTrimmer</c> (the first user message kept, a tool call never split from its result) and
        /// written in Birko's checkpoint format. Stored beside the plan, to keep plan files lean.
        /// </summary>
        public async Task SaveConversationCheckpointAsync(
            KoboldImplementationPlan plan,
            List<Message> conversation)
        {
            if (string.IsNullOrEmpty(plan.ProjectId) || string.IsNullOrEmpty(plan.TaskId) || string.IsNullOrEmpty(plan.PlanFilename))
            {
                _logger?.LogWarning("Cannot save conversation checkpoint: plan missing ProjectId, TaskId, or PlanFilename");
                return;
            }

            try
            {
                var plansDir = GetPlansDirectory(plan.ProjectId);
                Directory.CreateDirectory(plansDir);

                var trimmed = conversation.Count > MaxCheckpointMessages
                    ? ConversationTrimmer.Trim(conversation, MaxCheckpointMessages)
                    : conversation;

                var checkpoint = new TaskConversationCheckpoint
                {
                    TaskId = plan.TaskId,
                    ProjectId = plan.ProjectId,
                    StepIndex = plan.CurrentStepIndex,
                    BatchSteps = plan.BatchSteps?.ToList(),
                    SavedAt = DateTime.UtcNow,
                    Conversation = ConversationCheckpoint.Serialize(trimmed),
                    MessageCount = trimmed.Count,
                };

                var checkpointPath = GetCheckpointPath(plan.ProjectId, plan.PlanFilename);
                var json = JsonSerializer.Serialize(checkpoint, _jsonOptions);
                await AtomicText.WriteAsync(checkpointPath, json);

                _logger?.LogDebug(
                    "Saved conversation checkpoint for task {TaskId} at step {StepIndex} ({MessageCount} messages)",
                    plan.TaskId[..Math.Min(8, plan.TaskId.Length)], plan.CurrentStepIndex, checkpoint.MessageCount);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to save conversation checkpoint for task {TaskId}", plan.TaskId);
            }
        }

        /// <summary>
        /// Loads a conversation checkpoint for a plan.
        /// Returns null if no checkpoint exists or if loading fails.
        /// </summary>
        public async Task<TaskConversationCheckpoint?> LoadConversationCheckpointAsync(string projectId, string taskId)
        {
            try
            {
                // Look up plan filename from index
                var index = await LoadPlanIndexAsync(projectId);
                if (!index.TryGetValue(taskId, out var planFilename))
                {
                    return null;
                }

                var checkpointPath = GetCheckpointPath(projectId, planFilename);
                if (!File.Exists(checkpointPath))
                {
                    return null;
                }

                var json = await File.ReadAllTextAsync(checkpointPath);
                var checkpoint = JsonSerializer.Deserialize<TaskConversationCheckpoint>(json, _jsonOptions);
                if (checkpoint is { Conversation: null, Messages: { } legacy })
                    checkpoint.MessageCount = legacy.Count;

                if (checkpoint != null)
                {
                    _logger?.LogDebug(
                        "Loaded conversation checkpoint for task {TaskId} at step {StepIndex} ({MessageCount} messages)",
                        taskId[..Math.Min(8, taskId.Length)], checkpoint.StepIndex, checkpoint.MessageCount);
                }

                return checkpoint;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to load conversation checkpoint for task {TaskId}", taskId);
                return null;
            }
        }

        /// <summary>
        /// The checkpoint's conversation as the agent built it (Birko's <c>ConversationCheckpoint.Deserialize</c>), ready
        /// to resume. A file saved before TASK-133 is converted: each content through <c>ContentFromJson</c>, a tool
        /// result whose call was trimmed away dropped, and, when what is left does not open with a user turn, a short
        /// note that the start was trimmed put first (providers refuse a conversation opening with the assistant).
        /// </summary>
        public static List<Message> RestoreConversation(TaskConversationCheckpoint checkpoint)
        {
            if (checkpoint.Conversation != null)
                return ConversationCheckpoint.Deserialize(checkpoint.Conversation);

            var converted = (checkpoint.Messages ?? []).Select(m => new Message
            {
                Role = m.Role,
                Content = m.Content.HasValue ? ConversationCheckpoint.ContentFromJson(m.Content.Value) : null,
            }).ToList();
            var repaired = WithoutOrphanedToolResults(converted);
            if (repaired.Count > 0 && repaired[0].Role != "user")
                repaired.Insert(0, new Message { Role = "user", Content = "(The start of this conversation was trimmed when it was saved.)" });
            return repaired.Count > MaxCheckpointMessages ? ConversationTrimmer.Trim(repaired, MaxCheckpointMessages) : repaired;
        }

        // ContentBlock has no JSON names of its own; the wire names are camelCase (type, id, tool_use_id)
        private static readonly JsonSerializerOptions WireNames = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        /// <summary>Drops each message made only of tool results whose tool call is not earlier in the conversation.</summary>
        private static List<Message> WithoutOrphanedToolResults(List<Message> messages)
        {
            var calls = new HashSet<string>();
            var kept = new List<Message>();
            foreach (var message in messages)
            {
                var json = JsonSerializer.SerializeToElement(message.Content, WireNames);
                var blocks = new List<(string Type, string? Id)>();
                if (json.ValueKind == JsonValueKind.Array)
                    foreach (var block in json.EnumerateArray())
                    {
                        var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
                        if (type == "tool_use" && block.TryGetProperty("id", out var id)) blocks.Add(("tool_use", id.GetString()));
                        if (type == "tool_result" && block.TryGetProperty("tool_use_id", out var use)) blocks.Add(("tool_result", use.GetString()));
                    }
                if (blocks.Count > 0 && blocks.All(b => b.Type == "tool_result") && blocks.Any(b => b.Id == null || !calls.Contains(b.Id)))
                    continue;
                foreach (var (type, id) in blocks)
                    if (type == "tool_use" && id != null) calls.Add(id);
                kept.Add(message);
            }
            return kept;
        }

        /// <summary>
        /// Deletes the conversation checkpoint file for a task.
        /// Called when a task reaches a terminal state (Done/Failed) to prevent stale context files.
        /// </summary>
        public async Task<bool> DeleteConversationCheckpointAsync(string projectId, string taskId)
        {
            try
            {
                // Look up plan filename from index
                var index = await LoadPlanIndexAsync(projectId);
                if (!index.TryGetValue(taskId, out var planFilename))
                {
                    // No plan/checkpoint exists for this task
                    return false;
                }

                var checkpointPath = GetCheckpointPath(projectId, planFilename);
                if (!File.Exists(checkpointPath))
                {
                    return false;
                }

                File.Delete(checkpointPath);

                _logger?.LogDebug(
                    "Deleted conversation checkpoint for task {TaskId} (file: {Filename})",
                    taskId[..Math.Min(8, taskId.Length)], Path.GetFileName(checkpointPath));

                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to delete conversation checkpoint for task {TaskId}", taskId);
                return false;
            }
        }

        /// <summary>
        /// Saves a plan with debouncing to coalesce rapid writes.
        /// This is the preferred method for saving plans during Kobold execution.
        /// </summary>
        public async Task SavePlanDebouncedAsync(KoboldImplementationPlan plan)
        {
            if (string.IsNullOrEmpty(plan.ProjectId) || string.IsNullOrEmpty(plan.TaskId))
            {
                throw new ArgumentException("Plan must have ProjectId and TaskId set");
            }

            // A queue keeps only the latest plan it was handed, which for parallel batches is one sibling's copy
            if (plan.BatchSteps != null)
            {
                await SavePlanAsync(plan);
                return;
            }

            var planKey = GetPlanKey(plan.ProjectId, plan.TaskId);

            // Get or create save queue for this plan
            PlanSaveQueue queue;
            lock (_saveQueuesLock)
            {
                if (!_saveQueues.TryGetValue(planKey, out queue!))
                {
                    queue = new PlanSaveQueue(planKey, this, _logger, _debounceIntervalMs);
                    _saveQueues[planKey] = queue;
                }
            }

            // Queue the save (non-blocking, drops if already queued)
            queue.EnqueueSave(plan);
        }

        /// <summary>
        /// Immediately flushes any pending saves for a specific plan.
        /// Call this when a plan completes or when you need to ensure persistence.
        /// </summary>
        public async Task FlushPlanAsync(string projectId, string taskId)
        {
            var planKey = GetPlanKey(projectId, taskId);

            // A flushed queue's worker is stopped, so the queue is retired: left in place, every later debounced save of
            // the plan went into it and was never written (TASK-267, a reopen's revision among them)
            PlanSaveQueue? queue;
            lock (_saveQueuesLock)
            {
                if (_saveQueues.TryGetValue(planKey, out queue))
                    _saveQueues.Remove(planKey);
            }

            if (queue != null)
            {
                await queue.FlushAsync();
                queue.Dispose();
            }
        }

        /// <summary>
        /// Writes every plan still waiting in its save queue (TASK-388), for the server's stop. One at a time: the plans of a
        /// project share its index. A queue with nothing waiting is left alone, so a plan deleted since is not written back.
        /// </summary>
        public async Task FlushAllAsync(CancellationToken cancellationToken = default)
        {
            List<KoboldImplementationPlan> waiting;
            lock (_saveQueuesLock)
                waiting = _saveQueues.Values.Select(q => q.Pending).OfType<KoboldImplementationPlan>().ToList();

            foreach (var plan in waiting)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await FlushPlanAsync(plan.ProjectId, plan.TaskId);
            }
        }

        private PlanSaveQueue? QueueFor(string projectId, string taskId)
        {
            lock (_saveQueuesLock)
            {
                return _saveQueues.TryGetValue(GetPlanKey(projectId, taskId), out var queue) ? queue : null;
            }
        }

        /// <summary>
        /// Internal method to perform the actual save operation.
        /// Called by PlanSaveQueue after debouncing.
        /// </summary>
        internal async Task PerformSaveAsync(KoboldImplementationPlan plan)
        {
            await SaveNowAsync(plan);
        }

        private static string GetPlanKey(string projectId, string taskId) => $"{projectId}_{taskId}";

        /// <summary>
        /// Disposes resources used by the service. A save still waiting is dropped: call <see cref="FlushAllAsync"/> first.
        /// </summary>
        public void Dispose()
        {
            List<PlanSaveQueue> queuesToDispose;
            lock (_saveQueuesLock)
            {
                queuesToDispose = _saveQueues.Values.ToList();
                _saveQueues.Clear();
            }

            foreach (var queue in queuesToDispose)
            {
                queue.Dispose();
            }

            _indexLock.Dispose();
        }

        /// <summary>
        /// Manages a debounced save queue for a single plan.
        /// Coalesces rapid save requests into a single write operation.
        /// Similar to Drake's debouncing pattern for task files.
        /// </summary>
        private class PlanSaveQueue : IDisposable
        {
            private readonly string _planKey;
            private readonly KoboldPlanService _service;
            private readonly ILogger? _logger;
            private readonly int _debounceIntervalMs;
            private readonly Channel<KoboldImplementationPlan> _saveChannel;
            private readonly CancellationTokenSource _cts;
            private Task? _processingTask;
            private KoboldImplementationPlan? _latestPlan;
            // Bumped by every save request; a write records the request it covered, so Pending knows what still waits
            private long _requested;
            private long _written;

            public PlanSaveQueue(
                string planKey,
                KoboldPlanService service,
                ILogger? logger,
                int debounceIntervalMs)
            {
                _planKey = planKey;
                _service = service;
                _logger = logger;
                _debounceIntervalMs = debounceIntervalMs;
                _saveChannel = Channel.CreateBounded<KoboldImplementationPlan>(new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.DropWrite // Drop if already queued (coalesce)
                });
                _cts = new CancellationTokenSource();
                _processingTask = ProcessSaveQueueAsync(_cts.Token);
            }

            /// <summary>
            /// Queues a plan for saving (non-blocking, coalesces with pending saves).
            /// </summary>
            public void EnqueueSave(KoboldImplementationPlan plan)
            {
                // Store the latest plan state
                _latestPlan = plan;
                Interlocked.Increment(ref _requested);

                // Try to queue a save (non-blocking, drops if already queued)
                _saveChannel.Writer.TryWrite(plan);
            }

            /// <summary>
            /// Background task that processes save requests with debouncing.
            /// </summary>
            private async Task ProcessSaveQueueAsync(CancellationToken cancellationToken)
            {
                try
                {
                    while (!cancellationToken.IsCancellationRequested &&
                           await _saveChannel.Reader.WaitToReadAsync(cancellationToken))
                    {
                        // Drain the wake-ups (coalesce). The channel keeps the first plan queued, dropping later
                        // ones, so it is a signal only: what is written is _latestPlan (TASK-267: writing the channel's
                        // plan put an older copy over a revision queued after it)
                        while (_saveChannel.Reader.TryRead(out _)) { }

                        // Wait for debounce interval to allow more writes to coalesce
                        await Task.Delay(_debounceIntervalMs, cancellationToken);

                        while (_saveChannel.Reader.TryRead(out _)) { }

                        // Perform the actual save with the latest plan state
                        if (_latestPlan is { } latest && !cancellationToken.IsCancellationRequested)
                        {
                            try
                            {
                                var covered = Interlocked.Read(ref _requested);
                                await _service.PerformSaveAsync(latest);
                                Interlocked.Exchange(ref _written, covered);
                                _logger?.LogDebug(
                                    "Debounced save completed for plan {PlanKey} (task {TaskId})",
                                    _planKey[..Math.Min(20, _planKey.Length)],
                                    _latestPlan.TaskId[..Math.Min(8, _latestPlan.TaskId.Length)]);
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogWarning(ex, "Failed to save plan {PlanKey}", _planKey[..Math.Min(20, _planKey.Length)]);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected during disposal
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error processing save queue for plan {PlanKey}", _planKey[..Math.Min(20, _planKey.Length)]);
                }
            }

            /// <summary>
            /// Immediately flushes any pending save for this plan.
            /// </summary>
            public async Task FlushAsync()
            {
                // Cancel the background task
                _cts.Cancel();

                // Wait for processing to complete (with timeout)
                if (_processingTask != null)
                {
                    var completedTask = await Task.WhenAny(_processingTask, Task.Delay(5000));
                    if (completedTask != _processingTask)
                    {
                        _logger?.LogWarning("Timeout waiting for save queue to complete for plan {PlanKey}", _planKey[..Math.Min(20, _planKey.Length)]);
                    }
                }

                // Perform final save if there's a pending plan
                if (_latestPlan != null)
                {
                    try
                    {
                        var covered = Interlocked.Read(ref _requested);
                        await _service.PerformSaveAsync(_latestPlan);
                        Interlocked.Exchange(ref _written, covered);
                        _logger?.LogDebug(
                            "Flush completed for plan {PlanKey} (task {TaskId})",
                            _planKey[..Math.Min(20, _planKey.Length)],
                            _latestPlan.TaskId[..Math.Min(8, _latestPlan.TaskId.Length)]);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Failed to flush save for plan {PlanKey}", _planKey[..Math.Min(20, _planKey.Length)]);
                    }
                }
            }

            /// <summary>The plan waiting to be written, or null when everything queued has been written.</summary>
            public KoboldImplementationPlan? Pending =>
                Interlocked.Read(ref _requested) != Interlocked.Read(ref _written) ? _latestPlan : null;

            /// <summary>
            /// An immediate save of <paramref name="plan"/> (TASK-267): a write still waiting writes this plan, not an
            /// older one, when its debounce ends.
            /// </summary>
            public void Supersede(KoboldImplementationPlan plan) => _latestPlan = plan;

            public void Dispose()
            {
                _cts.Cancel();
                _processingTask?.Wait(1000); // Wait up to 1 second for graceful shutdown
                _cts.Dispose();
                _saveChannel.Writer.TryComplete();
            }
        }
    }
}
