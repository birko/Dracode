using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-293. CR-24: a WAL checkpoint deleted the whole log after a save, so an entry appended between the save's snapshot
/// and the delete was in neither the file nor the log. The checkpoint now clears only what came before the save's mark.
/// CR-23: each change started its own unordered write of the live record to the task store, failures swallowed, so two
/// quick changes could leave the older one stored. The writes now run in order, each with the record as it was.
/// </summary>
public class TaskStateOrderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_order_{Guid.NewGuid():N}");

    public TaskStateOrderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static WalEntry Entry(string taskId, TaskStatus status) =>
        new(DateTime.UtcNow, taskId, TaskStatus.Unassigned.ToString(), status.ToString());

    // --- CR-24 ---

    [Fact]
    public async Task A_checkpoint_keeps_an_entry_appended_after_the_saves_mark()
    {
        using var wal = new TaskStateWal(Path.Combine(_dir, "backend-tasks.md"));
        await wal.AppendAsync(Entry("before", TaskStatus.Working));
        var mark = await wal.MarkAsync();
        await wal.AppendAsync(Entry("after", TaskStatus.Done)); // logged while the save was writing

        await wal.CheckpointAsync(mark);

        (await wal.ReadAllAsync()).Select(e => e.TaskId).Should().Equal(["after"],
            "the save held the entries before its mark, and maybe not the one after it");
        wal.HasUncommittedChanges().Should().BeTrue();
    }

    [Fact]
    public async Task A_checkpoint_with_nothing_after_the_mark_clears_the_log()
    {
        using var wal = new TaskStateWal(Path.Combine(_dir, "backend-tasks.md"));
        await wal.AppendAsync(Entry("a", TaskStatus.Working));
        await wal.AppendAsync(Entry("b", TaskStatus.Done));
        var mark = await wal.MarkAsync();

        await wal.CheckpointAsync(mark);

        wal.HasUncommittedChanges().Should().BeFalse();
    }

    [Fact]
    public async Task A_mark_taken_before_any_entry_keeps_every_later_one()
    {
        using var wal = new TaskStateWal(Path.Combine(_dir, "backend-tasks.md"));
        var mark = await wal.MarkAsync();
        await wal.AppendAsync(Entry("x", TaskStatus.Working));
        await wal.AppendAsync(Entry("y", TaskStatus.Done));

        await wal.CheckpointAsync(mark);

        (await wal.ReadAllAsync()).Select(e => e.TaskId).Should().Equal("x", "y");
    }

    // --- CR-23 ---

    /// <summary>Records each write's status; the first update waits until released, or until a second update arrives.</summary>
    private sealed class SlowStore : ITaskRepository
    {
        private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _updates;

        public List<TaskStatus> Stored { get; } = [];
        public Task FirstEntered => _firstEntered.Task;
        public bool Fail { get; init; }

        public Task<string> AddTaskAsync(string projectId, string areaName, TaskRecord task) => Task.FromResult(task.Id);

        public async Task UpdateTaskAsync(TaskRecord task)
        {
            var status = task.Status; // what this write carries, read as it starts
            var n = Interlocked.Increment(ref _updates);
            if (Fail)
                throw new InvalidOperationException("the database is gone");
            if (n == 1)
            {
                _firstEntered.SetResult();
                // A second write that runs meanwhile is the defect; give it the chance, then go on
                await Task.WhenAny(_secondEntered.Task, Task.Delay(300));
            }
            else
            {
                _secondEntered.TrySetResult();
            }
            lock (Stored) Stored.Add(status);
        }

        public Task DeleteTaskAsync(string taskId) => Task.CompletedTask;
        public Task<TaskRecord?> GetByIdAsync(string taskId) => Task.FromResult<TaskRecord?>(null);
        public Task<List<TaskRecord>> GetByProjectAsync(string projectId) => Task.FromResult(new List<TaskRecord>());
        public Task<List<TaskRecord>> GetByProjectAndAreaAsync(string projectId, string areaName) => Task.FromResult(new List<TaskRecord>());
        public Task<List<TaskRecord>> GetByStatusAsync(TaskStatus status) => Task.FromResult(new List<TaskRecord>());
        public Task<List<TaskRecord>> GetByProjectAndStatusAsync(string projectId, TaskStatus status) => Task.FromResult(new List<TaskRecord>());
        public Task<List<TaskRecord>> GetByPriorityAsync(TaskPriority priority) => Task.FromResult(new List<TaskRecord>());
        public Task<int> CountByProjectAsync(string projectId) => Task.FromResult(0);
        public Task UpdateTasksAsync(IEnumerable<TaskRecord> tasks) => Task.CompletedTask;
        public Task SetErrorAsync(string taskId, string? errorMessage, string? errorCategory = null) => Task.CompletedTask;
        public Task ClearErrorAsync(string taskId) => Task.CompletedTask;
        public Task SetStatusAsync(string taskId, TaskStatus status) => Task.CompletedTask;
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                lock (Warnings) Warnings.Add(formatter(state, exception));
        }
    }

    private static (TaskTracker Tracker, TaskRecord Task) Tracked(ITaskRepository store, ILogger? logger = null)
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the API");
        tracker.Repository = store;
        tracker.ProjectId = "p";
        tracker.AreaName = "backend";
        tracker.Logger = logger;
        return (tracker, task);
    }

    [Fact]
    public async Task Two_quick_changes_reach_the_store_in_the_order_they_were_made()
    {
        var store = new SlowStore();
        var (tracker, task) = Tracked(store);

        tracker.UpdateTask(task, TaskStatus.Working);
        await store.FirstEntered.WaitAsync(TimeSpan.FromSeconds(10));
        tracker.UpdateTask(task, TaskStatus.Done);
        await tracker.StoreWritesSettled.WaitAsync(TimeSpan.FromSeconds(10));

        store.Stored.Should().Equal([TaskStatus.Working, TaskStatus.Done],
            "the later change is the one the store must end with");
    }

    [Fact]
    public async Task Each_write_carries_the_record_as_it_was_at_its_change()
    {
        var store = new SlowStore();
        var (tracker, task) = Tracked(store);

        // Both changes are made before either write starts reading the record
        tracker.UpdateTask(task, TaskStatus.Working);
        tracker.UpdateTask(task, TaskStatus.Done);
        await tracker.StoreWritesSettled.WaitAsync(TimeSpan.FromSeconds(10));

        store.Stored.Should().Equal(TaskStatus.Working, TaskStatus.Done);
    }

    [Fact]
    public async Task A_failed_store_write_is_logged_with_the_task_id()
    {
        var logger = new ListLogger();
        var (tracker, task) = Tracked(new SlowStore { Fail = true }, logger);

        tracker.UpdateTask(task, TaskStatus.Working);
        await tracker.StoreWritesSettled.WaitAsync(TimeSpan.FromSeconds(10));

        logger.Warnings.Should().ContainSingle().Which.Should().Contain(task.Id);
    }
}
