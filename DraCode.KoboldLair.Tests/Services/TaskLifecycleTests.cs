using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Task states in the lifecycle vocabulary (TASK-210, FEATURE-078 D1): to do · in progress · verify · done · cancelled, with
/// failed kept beside them and blocked a flag with its reason. Verify (7) and Cancelled (8) are appended to the stored
/// numbers; a finished task waiting on a person's review is in verify; a cancelled task is never picked up and the tasks
/// waiting on it are flagged blocked.
/// </summary>
public class TaskLifecycleTests : IAsyncLifetime
{
    private string _dir = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_lifecycle_states_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public void The_stored_numbers_stay_and_the_new_states_are_appended()
    {
        ((int)TaskStatus.Unassigned, (int)TaskStatus.NotInitialized, (int)TaskStatus.Working, (int)TaskStatus.Done,
            (int)TaskStatus.Failed, (int)TaskStatus.BlockedByFailure, (int)TaskStatus.AwaitingHumanDecision)
            .Should().Be((0, 1, 2, 3, 4, 5, 6));
        ((int)TaskStatus.Verify, (int)TaskStatus.Cancelled).Should().Be((7, 8));
    }

    [Theory]
    [InlineData(TaskStatus.Unassigned, "to do", null)]
    [InlineData(TaskStatus.BlockedByFailure, "to do", "blocked by a failed task")]
    [InlineData(TaskStatus.NotInitialized, "in progress", null)]
    [InlineData(TaskStatus.Working, "in progress", null)]
    [InlineData(TaskStatus.AwaitingHumanDecision, "in progress", "waiting on your answer")]
    [InlineData(TaskStatus.Verify, "verify", null)]
    [InlineData(TaskStatus.Done, "done", null)]
    [InlineData(TaskStatus.Failed, "failed", null)]
    [InlineData(TaskStatus.Cancelled, "cancelled", null)]
    public void Each_state_reads_in_the_lifecycle_vocabulary_with_its_blocked_flag(TaskStatus status, string state, string? blocked)
    {
        var task = new TaskRecord { Task = "[api-1] Build", Status = status };

        TaskLifecycle.State(status).Should().Be(state);
        TaskLifecycle.BlockedReason(task).Should().Be(blocked);
    }

    [Fact]
    public void A_task_waiting_on_a_cancelled_one_is_flagged_blocked()
    {
        var cancelled = new TaskRecord { Task = "[api-1] Build the store", Status = TaskStatus.Cancelled };
        var waiting = new TaskRecord { Task = "[api-2] Use the store (depends on: api-1)", Dependencies = ["api-1"] };
        var done = new TaskRecord { Task = "[api-3] Docs", Status = TaskStatus.Done, Dependencies = ["api-1"] };

        TaskLifecycle.BlockedReason(waiting, [cancelled, waiting, done]).Should().Be("waits on cancelled task api-1");
        TaskLifecycle.BlockedReason(done, [cancelled, waiting, done]).Should().BeNull("a finished task waits on nothing");
    }

    [Fact]
    public void The_task_file_shows_the_lifecycle_words_and_reads_every_state_back()
    {
        var file = Path.Combine(_dir, "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        var states = Enum.GetValues<TaskStatus>();
        foreach (var status in states)
            tracker.UpdateTask(tracker.AddTask($"[t-{(int)status}] A task"), status, "python");
        tracker.SaveToFile(file);
        File.Delete(Path.ChangeExtension(file, ".json")); // read back from the Markdown alone

        var text = File.ReadAllText(file);
        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(file);

        text.Should().Contain("to do · unassigned").And.Contain("in progress · working").And.Contain("verify")
            .And.Contain("cancelled").And.Contain("to do · blocked · blockedbyfailure")
            .And.Contain("in progress · blocked · awaitinghumandecision");
        reloaded.GetAllTasks().Select(t => t.Status).Should().BeEquivalentTo(states);
    }

    private (Drake Drake, TaskTracker Tracker) NewDrake()
    {
        var tracker = new TaskTracker();
        return (new Drake(_kobolds, tracker, Path.Combine(_dir, "api-tasks.md"), "ollama", projectId: "p"), tracker);
    }

    [Fact]
    public void Tasks_in_verify_or_cancelled_are_never_picked_up_and_one_waiting_on_a_cancelled_task_waits()
    {
        var (drake, tracker) = NewDrake();
        tracker.UpdateTask(tracker.AddTask("[api-1] In review"), TaskStatus.Verify, "python");
        tracker.UpdateTask(tracker.AddTask("[api-2] Dropped"), TaskStatus.Cancelled, "python");
        var waiting = tracker.AddTask("[api-3] Use it (depends on: api-2)");
        var free = tracker.AddTask("[api-4] Free");

        drake.GetUnassignedTasks().Select(r => r.Task.Id).Should().Equal(free.Id);
        waiting.Status.Should().Be(TaskStatus.Unassigned, "waiting on a cancelled task is a flag, not a failure");
    }

    [Theory]
    [InlineData(TaskStatus.Unassigned, true)]
    [InlineData(TaskStatus.BlockedByFailure, true)]
    [InlineData(TaskStatus.Failed, true)]
    [InlineData(TaskStatus.Working, true)]
    [InlineData(TaskStatus.Done, false)]
    [InlineData(TaskStatus.Cancelled, false)]
    [InlineData(TaskStatus.Verify, false)]
    [InlineData(TaskStatus.AwaitingHumanDecision, false)]
    public async Task A_task_not_finished_and_not_waiting_on_a_person_can_be_cancelled(TaskStatus status, bool cancels)
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build");
        tracker.UpdateTask(task, status, "python");

        var result = await drake.CancelTaskAsync(task.Id, "not needed any more");

        result.Outcome.Should().Be(cancels ? TaskCancelOutcome.Cancelled : TaskCancelOutcome.NotCancellable);
        task.Status.Should().Be(cancels ? TaskStatus.Cancelled : status);
        if (cancels) task.ErrorMessage.Should().Be("Cancelled: not needed any more");
        (await drake.CancelTaskAsync("no-such-task", null)).Outcome.Should().Be(TaskCancelOutcome.NotFound);
    }
}
