using System.Threading.Channels;
using Birko.AI.Models;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// A Drake's task state (TASK-310 seam 6, CR-42): the tracker it works from, the write-ahead log that makes a change
    /// survive a crash before the next save, the area's task file it saves to, debounced, and the replay of the log after a
    /// crash. A logged change and a save's mark and snapshot are one step against each other (<c>_walGate</c>, TASK-293);
    /// a closed store writes nothing more (TASK-292); an empty tracker never saves over a file holding tasks (TASK-178).
    /// Moved out of <see cref="Drake"/>, which delegates to it.
    /// </summary>
    internal sealed class TaskStateStore
    {
        private readonly string _path;
        private readonly ILogger? _logger;
        private readonly Func<Func<Task>?> _afterSave;
        private readonly TaskStateWal _wal;
        // A logged change (its WAL entry and the tracker update) against a save's WAL mark and snapshot (TASK-293)
        private readonly SemaphoreSlim _walGate = new(1, 1);
        private readonly Channel<bool> _saveChannel;
        private readonly Task _saveTask;
        private readonly TimeSpan _debounceInterval;
        // A debounced save is waiting (a reload writes it before reading), and the store was closed (TASK-292)
        private int _savePending;
        private volatile bool _closed;

        /// <param name="afterSave">Read at each save: what runs after the file was written (the plan rendering, TASK-212).</param>
        internal TaskStateStore(TaskTracker tracker, string path, ILogger? logger, Func<Func<Task>?> afterSave,
            TimeSpan? debounceInterval = null)
        {
            Tracker = tracker;
            _path = path;
            _logger = logger;
            _afterSave = afterSave;
            _debounceInterval = debounceInterval ?? TimeSpan.FromSeconds(2);
            _wal = new TaskStateWal(path, logger);

            // Bounded to 1 to coalesce writes
            _saveChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite // Discard if already queued
            });
            _saveTask = ProcessSaveQueueAsync();
        }

        internal TaskTracker Tracker { get; }

        /// <summary>Whether the log holds changes the task file has not saved: a crash came between them.</summary>
        internal bool HasUncommittedChanges => _wal.HasUncommittedChanges();

        /// <summary>Whether a debounced save is waiting.</summary>
        internal bool SavePending => Volatile.Read(ref _savePending) == 1;

        /// <summary>
        /// Changes a task's status, logged first: the entry and the change are one step against a save's mark and snapshot
        /// (TASK-293); a save between them held neither, and its checkpoint deleted the entry. An error is recorded with
        /// its classification; Done clears an earlier one.
        /// </summary>
        internal async Task UpdateAsync(TaskRecord task, TaskStatus newStatus, string? assignedAgent = null, string? errorMessage = null,
            LlmFailure? failure = null, ErrorClassifier.ErrorCategory? category = null)
        {
            await _walGate.WaitAsync();
            try
            {
                var previousStatus = task.Status.ToString();
                await _wal.AppendAsync(new WalEntry(
                    DateTime.UtcNow, task.Id, previousStatus, newStatus.ToString(), assignedAgent, errorMessage, failure,
                    category?.ToString()));

                Tracker.UpdateTask(task, newStatus, assignedAgent);

                if (!string.IsNullOrEmpty(errorMessage))
                    Tracker.SetError(task, errorMessage, failure, category);
                else if (newStatus == TaskStatus.Done)
                    // A task that had transient errors and then succeeded keeps none of them
                    Tracker.ClearError(task);
            }
            finally
            {
                _walGate.Release();
            }
        }

        /// <summary>
        /// Logs a task's landed commit, so a replay after a crash before the next save keeps the task Done with its commit
        /// rather than demoting it (TASK-286, CR-10).
        /// </summary>
        internal Task LogCommitAsync(TaskRecord task, string commitSha) =>
            _wal.AppendAsync(new WalEntry(DateTime.UtcNow, task.Id, task.Status.ToString(),
                task.Status.ToString(), task.AssignedAgent, CommitSha: commitSha));

        /// <summary>
        /// Writes the task file (JSON and markdown) and clears the log entries it holds. TASK-178: a tracker holding no
        /// tasks does not write over a file that holds some, since Drake never removes tasks; that tracker loaded nothing
        /// from a file it could not read, and saving would destroy the tasks. The log is kept in that case too.
        /// </summary>
        internal async Task WriteAsync()
        {
            if (_closed)
            {
                _logger?.LogWarning("Not saving {Path}: this Drake was closed, and the file is its successor's", _path);
                return;
            }

            Interlocked.Exchange(ref _savePending, 0);

            if (Tracker.GetAllTasks().Count == 0 && TaskTracker.FileHoldsTasks(_path))
            {
                _logger?.LogWarning("Not saving an empty task list over {Path}: the file holds tasks this Drake could not load", _path);
                return;
            }

            // The mark and the snapshot are taken together, between logged changes (TASK-293), so the checkpoint clears
            // exactly the entries this save holds and keeps any appended after it
            long mark;
            await _walGate.WaitAsync();
            try
            {
                mark = await _wal.MarkAsync();
                await Tracker.SaveToFileAsync(_path, "Drake Task Report");
            }
            finally
            {
                _walGate.Release();
            }
            await _wal.CheckpointAsync(mark);

            if (_afterSave() is { } afterSave)
            {
                try { await afterSave(); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Could not render the project's plan after saving {Path}", _path); }
            }
        }

        /// <summary>Queues a debounced save: rapid calls make one write after the debounce interval.</summary>
        internal void QueueSave()
        {
            Interlocked.Exchange(ref _savePending, 1);
            _saveChannel.Writer.TryWrite(true);
        }

        private async Task ProcessSaveQueueAsync()
        {
            try
            {
                while (await _saveChannel.Reader.WaitToReadAsync())
                {
                    // Drain any pending requests (coalesce)
                    while (_saveChannel.Reader.TryRead(out _)) { }

                    // Wait for debounce interval to allow more writes to coalesce
                    await Task.Delay(_debounceInterval);

                    // Drain again in case more came in during the delay
                    while (_saveChannel.Reader.TryRead(out _)) { }

                    try
                    {
                        await WriteAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Failed to save task file: {Path}", _path);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Channel was closed, exit gracefully
            }
        }

        /// <summary>Ends the save queue, writes once more, and closes: called on a graceful shutdown.</summary>
        internal async Task FlushAndCloseAsync()
        {
            try
            {
                _saveChannel.Writer.TryComplete();
                await Task.WhenAny(_saveTask, Task.Delay(5000));
                await WriteAsync();
                _closed = true;
                _logger?.LogInformation("Drake flushed and closed successfully for {Path}", _path);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error during Drake flush for {Path}", _path);
            }
        }

        /// <summary>
        /// Closes without a final save (TASK-292): the project is being re-analysed, cancelled or deleted, so its tasks are
        /// not written back. A save already queued is dropped, and every later write is refused.
        /// </summary>
        internal async Task CloseWithoutSavingAsync()
        {
            _closed = true;
            _saveChannel.Writer.TryComplete();
            await Task.WhenAny(_saveTask, Task.Delay(5000));
        }

        /// <summary>
        /// Reads the task file back into the tracked records in place (TASK-292): a save still in its debounce is written
        /// first, and a handler holding a task across a model call changes the tracked task. Returns the tasks loaded.
        /// </summary>
        internal async Task<int> ReloadAsync()
        {
            if (SavePending)
                await WriteAsync();
            return await Tracker.ReloadFromFileAsync(_path);
        }

        /// <summary>
        /// Replays the log after a crash and saves the result. A Done with no commit recorded in a project with a repository
        /// is demoted to Failed for a rerun (the run crashed before its commit), unless the log holds the commit that landed
        /// (TASK-286, CR-10).
        /// </summary>
        internal async Task ReplayAsync(Func<Task<bool>> hasRepository)
        {
            try
            {
                var entries = await _wal.ReadAllAsync();
                if (entries.Count == 0)
                {
                    _logger?.LogInformation("WAL recovery: No entries to replay");
                    return;
                }

                _logger?.LogInformation("WAL recovery: Replaying {Count} state changes", entries.Count);

                // The commits that landed (TASK-286, CR-10), and whether this project can have one at all
                var landed = entries.Where(e => !string.IsNullOrEmpty(e.CommitSha))
                    .GroupBy(e => e.TaskId).ToDictionary(g => g.Key, g => g.Last().CommitSha!);
                var repository = await hasRepository();

                foreach (var entry in entries)
                {
                    var task = Tracker.GetTaskById(entry.TaskId);
                    if (task == null)
                    {
                        _logger?.LogWarning("WAL recovery: Task {TaskId} not found, skipping", entry.TaskId);
                        continue;
                    }

                    // A landed commit's entry carries only its SHA, read above (TASK-286)
                    if (!string.IsNullOrEmpty(entry.CommitSha))
                        continue;

                    if (Enum.TryParse<TaskStatus>(entry.NewStatus, out var newStatus))
                    {
                        if (newStatus == TaskStatus.Done && landed.TryGetValue(entry.TaskId, out var sha))
                        {
                            task.CommitSha = sha; // committed before the crash; only the save was lost
                            task.CommitFailed = false; // the file still held the attempt before (TASK-394)
                        }

                        // Done in the log with no commit: the run crashed between the log and the commit, so it reruns
                        if (newStatus == TaskStatus.Done && string.IsNullOrEmpty(task.CommitSha) && repository)
                        {
                            Tracker.UpdateTask(task, TaskStatus.Failed, entry.AssignedAgent);
                            Tracker.SetError(task,
                                "WAL recovery: task reached Done in WAL but no commit was recorded — likely crashed mid-flow. Retrying.");
                            _logger?.LogWarning(
                                "WAL recovery: {TaskId} Done→Failed (no CommitSha — crash before commit completed)",
                                entry.TaskId);
                            continue;
                        }

                        Tracker.UpdateTask(task, newStatus, entry.AssignedAgent);

                        if (!string.IsNullOrEmpty(entry.ErrorMessage))
                        {
                            Tracker.SetError(task, entry.ErrorMessage, entry.Failure,
                                Enum.TryParse<ErrorClassifier.ErrorCategory>(entry.ErrorCategory, out var category) ? category : null);
                        }
                        else if (newStatus == TaskStatus.Done)
                        {
                            Tracker.ClearError(task); // the file still held the error of the attempt before (TASK-373)
                        }

                        _logger?.LogDebug("WAL recovery: {TaskId} → {NewStatus}", entry.TaskId, entry.NewStatus);
                    }
                }

                await WriteAsync();
                _logger?.LogInformation("WAL recovery completed successfully");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "WAL recovery failed");
            }
        }
    }
}
