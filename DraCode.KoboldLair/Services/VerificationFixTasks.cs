using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The fix tasks a failed project verification adds to the <c>verification-fixes</c> area (TASK-178). Written through
    /// <see cref="TaskTracker"/>, as Wyvern writes every other area, so Drake loads them from the JSON beside the markdown.
    /// </summary>
    public static class VerificationFixTasks
    {
        public const string AreaName = "verification-fixes";
        public const string FileName = "verification-fixes-tasks.md";
        private const string Title = "KoboldLair verification-fixes Tasks";
        private const int MaxErrorLength = 200;

        /// <summary>How each fix task's text starts; a task with this start that is not finished is the check type's open fix.</summary>
        public static string DescriptionPrefix(string checkType) => $"Fix {checkType} failure:";

        /// <summary>
        /// Adds one fix task per failed check to the area file at <paramref name="taskFilePath"/>, skipping a check type
        /// whose fix task is still open, and saves the file only when something was added.
        /// <para>With <paramref name="limits"/> (TASK-263), a check gives up instead of getting another fix when:</para>
        /// <list type="bullet">
        /// <item>its command cannot run here;</item>
        /// <item>its last fix was cancelled by a person;</item>
        /// <item>it already had <see cref="VerificationFixLimits.MaxFixRounds"/> fixes;</item>
        /// <item>it fails with the same output right after its last fix.</item>
        /// </list>
        /// When any check gives up, nothing is added for the others either, since the project cannot pass anyway.
        /// </summary>
        public static async Task<VerificationFixOutcome> AddAsync(
            string taskFilePath, IEnumerable<VerificationCheck> failedChecks, VerificationFixLimits? limits = null,
            ILogger? logger = null)
        {
            var tracker = new TaskTracker();
            await tracker.LoadFromFileAsync(taskFilePath);
            var checks = failedChecks.ToList();

            var gaveUp = new List<VerificationGiveUp>();
            if (limits != null)
            {
                foreach (var check in checks)
                {
                    if (GiveUpReason(tracker, check, limits) is { } reason)
                        gaveUp.Add(new VerificationGiveUp(check, reason));
                }
                if (gaveUp.Count > 0)
                {
                    foreach (var g in gaveUp)
                        logger?.LogWarning("Verification check {CheckType} gives up: {Reason}", g.Check.CheckType, g.Reason);
                    return new VerificationFixOutcome([], gaveUp);
                }
            }

            var added = new List<TaskRecord>();
            foreach (var check in checks)
            {
                var prefix = DescriptionPrefix(check.CheckType);
                var open = tracker.GetAllTasks().FirstOrDefault(t =>
                    IsOpen(t) && t.Task.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (open != null)
                {
                    logger?.LogDebug("Fix task {TaskId} for {CheckType} is still open; not adding another", open.Id, check.CheckType);
                    continue;
                }

                var task = tracker.AddTask($"{prefix} {check.Command}. Error: {ErrorOf(check)}", PriorityOf(check.Priority));
                added.Add(task);
                logger?.LogInformation("Created fix task {TaskId} for {CheckType} failure", task.Id, check.CheckType);
            }

            if (added.Count > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(taskFilePath))!);
                await tracker.SaveToFileAsync(taskFilePath, Title);
            }
            return new VerificationFixOutcome(added, gaveUp);
        }

        /// <summary>A cancelled fix is over like a done one (TASK-397): it used to count as open forever, and nothing followed.</summary>
        private static bool IsOpen(TaskRecord task) => task.Status is not (TaskStatus.Done or TaskStatus.Cancelled);

        /// <summary>Why <paramref name="check"/> gets no further fix, or null when it may get one.</summary>
        private static string? GiveUpReason(TaskTracker tracker, VerificationCheck check, VerificationFixLimits limits)
        {
            if (CannotRunHere(check))
                return $"its command cannot run here ({FirstLine(check.Output)}): the environment, not the code, needs changing";

            var prefix = DescriptionPrefix(check.CheckType);
            var fixes = tracker.GetAllTasks().Where(t => t.Task.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (fixes.Any(IsOpen))
                return null; // its fix is still open: skipped, as before
            if (fixes.LastOrDefault()?.Status == TaskStatus.Cancelled)
                return "it still fails, and its fix task was cancelled";
            if (fixes.Count >= limits.MaxFixRounds)
                return $"it still fails after {fixes.Count} fix rounds (the most a check gets is {limits.MaxFixRounds})";
            var last = fixes.LastOrDefault();
            if (last != null && last.Task.EndsWith($"Error: {ErrorOf(check)}", StringComparison.Ordinal))
                return "it fails with the same output right after its last fix: that fix changed nothing the check reads";
            return null;
        }

        /// <summary>A step whose command does not exist here: bash's 127, cmd's 9009, or the shells' own words for it.</summary>
        internal static bool CannotRunHere(VerificationCheck check) =>
            check.ExitCode is 127 or 9009
            || Regex.IsMatch(check.Output ?? "", @"command not found|is not recognized as (an internal or external command|the name of a cmdlet)",
                RegexOptions.IgnoreCase);

        private static string ErrorOf(VerificationCheck check)
        {
            var error = Regex.Replace(check.Output ?? "", @"\s+", " ").Trim();
            return error.Length > MaxErrorLength ? error[..MaxErrorLength] + "..." : error;
        }

        private static string FirstLine(string? text) =>
            (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).FirstOrDefault() ?? "no output";

        private static TaskPriority PriorityOf(VerificationCheckPriority priority) => priority switch
        {
            VerificationCheckPriority.Critical => TaskPriority.Critical,
            VerificationCheckPriority.High => TaskPriority.High,
            VerificationCheckPriority.Medium => TaskPriority.Normal,
            _ => TaskPriority.Low
        };
    }

    /// <summary>How far a failing verification may go in filing fixes (TASK-263); <c>KoboldLair:Verification:MaxFixRounds</c>.</summary>
    public sealed record VerificationFixLimits(int MaxFixRounds = 3);

    /// <summary>A check that gets no further fix, and why.</summary>
    public sealed record VerificationGiveUp(VerificationCheck Check, string Reason);

    /// <summary>The fix tasks filed, or the checks that gave up (then nothing was filed).</summary>
    public sealed record VerificationFixOutcome(IReadOnlyList<TaskRecord> Added, IReadOnlyList<VerificationGiveUp> GaveUp);
}
