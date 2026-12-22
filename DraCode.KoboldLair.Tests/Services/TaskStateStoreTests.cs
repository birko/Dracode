using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-310 seam 6 (CR-42): a Drake's task state is <see cref="TaskStateStore"/>'s, out of <c>Drake.cs</c>: a change is
/// logged before the tracker takes it, a save writes the file and clears what it holds from the log, saves are debounced,
/// a closed store writes nothing, an empty tracker never saves over tasks, a reload writes a waiting save first, and a
/// replay after a crash demotes a Done that never committed. Drake's use of it stays covered through Drake
/// (<c>TaskReloadTests</c>, <c>TaskStateOrderTests</c>, the WAL replay tests).
/// </summary>
public class TaskStateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_state_{Guid.NewGuid():N}");
    private string TaskFile => Path.Combine(_dir, "backend-tasks.md");

    public TaskStateStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private (TaskStateStore Store, TaskTracker Tracker, List<int> Saves) Store(TimeSpan? debounce = null)
    {
        var tracker = new TaskTracker();
        var saves = new List<int>();
        var store = new TaskStateStore(tracker, TaskFile, null, () => () => { lock (saves) saves.Add(1); return Task.CompletedTask; },
            debounce ?? TimeSpan.FromMilliseconds(20));
        return (store, tracker, saves);
    }

    private async Task<TaskTracker> Saved()
    {
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(TaskFile);
        return tracker;
    }

    [Fact]
    public async Task A_change_is_logged_first_and_a_save_clears_what_it_holds_from_the_log()
    {
        var (store, tracker, saves) = Store();
        var task = tracker.AddTask("[api-1] Build the API");

        await store.UpdateAsync(task, TaskStatus.Working, "coding");

        task.Status.Should().Be(TaskStatus.Working);
        store.HasUncommittedChanges.Should().BeTrue("the change is in the log until a save holds it");

        await store.WriteAsync();

        store.HasUncommittedChanges.Should().BeFalse();
        (await Saved()).GetAllTasks().Single().Status.Should().Be(TaskStatus.Working);
        saves.Should().HaveCount(1, "the hook after a save ran once");
    }

    [Fact]
    public async Task An_error_is_recorded_with_its_category_and_a_later_Done_clears_it()
    {
        var (store, tracker, _) = Store();
        var task = tracker.AddTask("[api-1] Build the API");

        await store.UpdateAsync(task, TaskStatus.Failed, errorMessage: "timed out", category: ErrorClassifier.ErrorCategory.Transient);
        task.ErrorMessage.Should().Be("timed out");

        await store.UpdateAsync(task, TaskStatus.Done);
        task.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Rapid_queued_saves_make_one_write()
    {
        var (store, tracker, saves) = Store(TimeSpan.FromMilliseconds(200));
        tracker.AddTask("[api-1] Build the API");

        store.QueueSave();
        store.QueueSave();
        store.QueueSave();
        store.SavePending.Should().BeTrue();
        await Task.Delay(800);

        saves.Should().HaveCount(1);
        store.SavePending.Should().BeFalse();
    }

    [Fact]
    public async Task A_store_closed_without_saving_writes_nothing_more()
    {
        var (store, tracker, saves) = Store();
        tracker.AddTask("[api-1] Build the API");

        await store.CloseWithoutSavingAsync();
        await store.WriteAsync();

        File.Exists(TaskFile).Should().BeFalse();
        saves.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flush_writes_once_more_then_refuses()
    {
        var (store, tracker, _) = Store();
        var task = tracker.AddTask("[api-1] Build the API");

        await store.FlushAndCloseAsync();
        File.Exists(TaskFile).Should().BeTrue();

        tracker.UpdateTask(task, TaskStatus.Done);
        await store.WriteAsync();
        (await Saved()).GetAllTasks().Single().Status.Should().Be(TaskStatus.Unassigned, "a closed store's file is its successor's");
    }

    [Fact]
    public async Task An_empty_tracker_never_saves_over_a_file_holding_tasks()
    {
        var (first, tracker, _) = Store();
        tracker.AddTask("[api-1] Build the API");
        await first.WriteAsync();

        var (empty, _, saves) = Store();
        await empty.WriteAsync();

        (await Saved()).GetAllTasks().Should().ContainSingle();
        saves.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_writes_a_waiting_save_first_and_keeps_the_tracked_records()
    {
        var (store, tracker, _) = Store(TimeSpan.FromMinutes(5));
        var task = tracker.AddTask("[api-1] Build the API");
        await store.WriteAsync();

        tracker.UpdateTask(task, TaskStatus.Working);
        store.QueueSave(); // waits five minutes

        (await store.ReloadAsync()).Should().Be(1);

        task.Status.Should().Be(TaskStatus.Working, "the waiting save was written before the file was read back");
        tracker.GetAllTasks().Single().Should().BeSameAs(task);
    }

    // --- replay after a crash (TASK-286) ----------------------------------------------------------------------------

    private async Task<string> CrashAfterDone(bool commitLogged)
    {
        var (store, tracker, _) = Store();
        var task = tracker.AddTask("[api-1] Build the API");
        await store.WriteAsync();
        await store.UpdateAsync(task, TaskStatus.Done, "coding");
        if (commitLogged)
            await store.LogCommitAsync(task, "abc1234def");
        await store.CloseWithoutSavingAsync(); // the crash: the save never ran
        return task.Id;
    }

    [Fact]
    public async Task A_replayed_Done_with_no_commit_in_a_repository_is_failed_for_a_rerun()
    {
        var id = await CrashAfterDone(commitLogged: false);
        var tracker = await Saved();
        var store = new TaskStateStore(tracker, TaskFile, null, () => null);
        store.HasUncommittedChanges.Should().BeTrue();

        await store.ReplayAsync(() => Task.FromResult(true));

        var task = tracker.GetTaskById(id)!;
        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().Contain("WAL recovery");
        store.HasUncommittedChanges.Should().BeFalse("the replay saved");
    }

    [Fact]
    public async Task A_replayed_Done_whose_commit_landed_stays_Done_with_it()
    {
        var id = await CrashAfterDone(commitLogged: true);
        var tracker = await Saved();

        await new TaskStateStore(tracker, TaskFile, null, () => null).ReplayAsync(() => Task.FromResult(true));

        var task = tracker.GetTaskById(id)!;
        task.Status.Should().Be(TaskStatus.Done);
        task.CommitSha.Should().Be("abc1234def");
    }

    [Fact]
    public async Task Without_a_repository_a_replayed_Done_stays_Done()
    {
        var id = await CrashAfterDone(commitLogged: false);
        var tracker = await Saved();

        await new TaskStateStore(tracker, TaskFile, null, () => null).ReplayAsync(() => Task.FromResult(false));

        tracker.GetTaskById(id)!.Status.Should().Be(TaskStatus.Done);
    }
}
