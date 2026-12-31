using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services.Checks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-310 seam 1 (CR-42): what happens when a Kobold's run ends is <see cref="TaskCompletionPipeline"/>'s, out of
/// <c>Drake.cs</c>: the Kobold's status reaches its task once, one sync at a time (TASK-292), a terminal status is saved
/// at once, and a task Drake took from the Kobold or one waiting on a person is left as it is. Its verification,
/// acceptance, handoff and commit steps stay covered through Drake (<c>CompletionPathTests</c>,
/// <c>PostTaskVerificationGateTests</c>, <c>TaskAcceptanceGateTests</c>, <c>HandoffNoteTests</c>).
/// </summary>
public class TaskCompletionPipelineTests : IAsyncLifetime
{
    private const string ProjectId = "proj-pipeline";
    private string _dir = null!;
    private string _taskFile = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        _taskFile = Path.Combine(_dir, "tasks", "backend-tasks.md");
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private sealed class Replying(LlmResponse response) : ILlmProvider
    {
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(response);
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static readonly LlmResponse Finished = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "The store is written." }]
    };

    private (Drake Drake, TaskRecord Task, List<int> Saves) DrakeWithWorkingTask()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the store");
        task.Status = TaskStatus.Working;
        var drake = new Drake(_kobolds, tracker, _taskFile, "ollama", projectId: ProjectId);
        var saves = new List<int>();
        drake.OnTasksSaved = () => { lock (saves) saves.Add(1); return Task.CompletedTask; };
        return (drake, task, saves);
    }

    private async Task<Kobold> RanTo(TaskRecord task, LlmResponse reply)
    {
        var kobold = new Kobold(new CodingAgent(new Replying(reply), new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);
        return kobold;
    }

    private async Task<TaskStatus> StatusOnDisk(TaskRecord task)
    {
        var saved = new TaskTracker();
        await saved.LoadFromFileAsync(_taskFile);
        return saved.GetTaskById(task.Id)!.Status;
    }

    [Fact]
    public async Task A_finished_run_makes_its_task_Done_and_saves_it_at_once()
    {
        var (drake, task, saves) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, Finished);
        kobold.Status.Should().Be(KoboldStatus.Done);

        await new TaskCompletionPipeline(drake).SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Done);
        (await StatusOnDisk(task)).Should().Be(TaskStatus.Done, "a terminal status is saved without the debounce");
        saves.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_failed_run_makes_its_task_Failed_with_the_error()
    {
        var (drake, task, _) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, LlmResponse.Error("LLM error: 401 unauthorized", new LlmFailure(LlmFailureKind.Unauthorized, 401)));
        kobold.Status.Should().Be(KoboldStatus.Failed);

        await new TaskCompletionPipeline(drake).SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().Contain("401");
        (await StatusOnDisk(task)).Should().Be(TaskStatus.Failed);
    }

    [Fact]
    public async Task A_run_already_synced_to_its_end_is_not_synced_again()
    {
        var (drake, task, saves) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, Finished);
        var pipeline = new TaskCompletionPipeline(drake);

        await pipeline.SyncTaskFromKoboldAsync(kobold);
        await pipeline.SyncTaskFromKoboldAsync(kobold);

        saves.Should().HaveCount(1, "the second sync found the task at the run's end already");
    }

    [Fact]
    public async Task Concurrent_syncs_of_one_run_take_the_Done_path_once()
    {
        var (drake, task, saves) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, Finished);
        var pipeline = new TaskCompletionPipeline(drake);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => pipeline.SyncTaskFromKoboldAsync(kobold))));

        task.Status.Should().Be(TaskStatus.Done);
        saves.Should().HaveCount(1, "one sync at a time per task (TASK-292)");
    }

    [Fact]
    public async Task A_run_Drake_took_the_task_from_writes_nothing()
    {
        var (drake, task, saves) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, Finished);
        drake._settledKobolds.TryAdd(kobold.Id, 0); // a refinement or a cancel took the task (TASK-257)

        await new TaskCompletionPipeline(drake).SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Working);
        saves.Should().BeEmpty();
    }

    /// <summary>A checker that takes long enough for something to happen to the task meanwhile.</summary>
    private sealed class SlowChecker(Func<Task> meanwhile, params TaskFinding[] findings) : ITaskChecker
    {
        public string Name => "slow";
        public int Cost => 1;
        public async Task<IReadOnlyList<TaskFinding>> CheckAsync(TaskCheckInput input, CancellationToken cancellationToken = default)
        {
            await meanwhile();
            return findings;
        }
    }

    private (Drake Drake, TaskRecord Task) DrakeWithChecks(Func<Drake, TaskRecord, Task> meanwhile, bool finding)
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the store");
        tracker.UpdateTask(task, TaskStatus.Working, "coding");
        var drake = new Drake(_kobolds, tracker, _taskFile, "ollama", projectId: ProjectId,
            acceptance: new VerificationConfiguration { TaskAcceptanceEnabled = true });
        drake.TaskChecks = new TaskCheckRunner([new SlowChecker(() => meanwhile(drake, task),
            finding ? [new TaskFinding("slow", "missing", "the store is not written", "Build the store")] : [])]);
        return (drake, task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_task_cancelled_while_its_finished_work_is_checked_stays_cancelled(bool finding)
    {
        var (drake, task) = DrakeWithChecks((d, t) => d.CancelTaskAsync(t.Id, "not needed"), finding);
        var kobold = await RanTo(task, Finished);

        await drake.SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Cancelled);
        task.AcceptanceAttempts.Should().Be(0, "it is not reopened either");
        (await StatusOnDisk(task)).Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task A_recovered_task_cancelled_while_it_is_checked_stays_cancelled()
    {
        var (drake, task) = DrakeWithChecks((d, t) => d.CancelTaskAsync(t.Id, "not needed"), finding: false);

        await drake._completion.CompleteOrphanedTaskAsync(task);

        task.Status.Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task A_task_given_to_another_agent_type_while_it_is_checked_is_not_marked_done()
    {
        var kobold = (Kobold?)null;
        var (drake, task) = DrakeWithChecks(async (d, t) =>
        {
            d._settledKobolds.TryAdd(kobold!.Id, 0); // what taking the task from its runs records
            await d.ReassignTaskAsync(t, "python");
        }, finding: false);
        kobold = await RanTo(task, Finished);

        await drake.SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AssignedAgent.Should().Be("python");
    }

    [Theory]
    [InlineData(TaskStatus.Cancelled, false)]
    [InlineData(TaskStatus.Working, true)]
    public async Task The_runs_last_write_is_dropped_once_the_task_is_taken(TaskStatus status, bool written)
    {
        var (drake, task, _) = DrakeWithWorkingTask();
        task.Status = status;
        var wrote = false;

        (await drake._completion.UnlessTakenAsync(task, null, () => { wrote = true; return Task.CompletedTask; })).Should().Be(written);

        wrote.Should().Be(written);
    }

    [Fact]
    public async Task A_cancel_waits_for_the_runs_last_write_and_then_finds_the_task_done()
    {
        var (drake, task, _) = DrakeWithWorkingTask();
        var writing = new TaskCompletionSource();
        var end = drake._completion.UnlessTakenAsync(task, null, async () => { await writing.Task; task.Status = TaskStatus.Done; });

        var cancel = drake.CancelTaskAsync(task.Id, null);
        writing.SetResult();
        await end;

        (await cancel).Outcome.Should().Be(TaskCancelOutcome.NotCancellable);
        task.Status.Should().Be(TaskStatus.Done);
    }

    [Fact]
    public async Task A_task_waiting_on_a_person_leaves_its_state_only_through_its_decision()
    {
        var (drake, task, saves) = DrakeWithWorkingTask();
        var kobold = await RanTo(task, Finished);
        task.Status = TaskStatus.AwaitingHumanDecision;

        await new TaskCompletionPipeline(drake).SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        saves.Should().BeEmpty();
    }
}
