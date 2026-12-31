using System.Text.Json;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Orchestration.Services;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-390: the files "in use by another agent" are those of the other tasks' plans in progress, never the asking task's
/// own, and an agent is at work only until its run ends, whatever the outcome. A run cancelled, parked or left unfinished
/// kept its files in use until a restart.
/// </summary>
public class AgentsAtWorkTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private KoboldFactory _kobolds = null!;
    private DrakeFactory _drakes = null!;
    private KoboldPlanService _plans = null!;
    private SharedPlanningContextService _shared = null!;
    private Project _project = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_atwork_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "p", "tasks"));
        Directory.CreateDirectory(Path.Combine(_dir, "p", "workspace", "src"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "p", "workspace", "src", "api.py"), "x = 1\n");
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        };
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _kobolds = new KoboldFactory(_repo, NullLoggerFactory.Instance, config);
        _plans = new KoboldPlanService(_dir, projectRepository: _repo, debounceIntervalMs: 0);
        _shared = new SharedPlanningContextService(_dir, _plans, _repo);
        _drakes = new DrakeFactory(_kobolds, providers, config, NullLoggerFactory.Instance, projectRepository: _repo,
            sharedPlanningContext: _shared) { PlanService = _plans };

        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] build the endpoint");
        tracker.AddTask("[api-2] document it");
        tracker.SaveToFile(TaskFile);
        await File.WriteAllTextAsync(SpecPath, "# p");
        _project = new Project
        {
            Name = "p", OwnerId = "o", Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = SpecPath, Output = Path.Combine(_dir, "p"), TaskFiles = { ["api"] = TaskFile } }
        };
        _project.Agents.Kobold.MaxParallel = 3;
        await _repo.AddAsync(_project);
    }

    public Task DisposeAsync()
    {
        _drakes.RemoveAllDrakesForProject(_project.Id);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private string SpecPath => Path.Combine(_dir, "p", "specification.md");
    private string TaskFile => Path.Combine(_dir, "p", "tasks", "api-tasks.md");
    private Drake NewDrake() => _drakes.CreateDrake(taskFilePath: TaskFile, drakeName: "p:api", specificationPath: SpecPath, projectId: _project.Id);

    private async Task<KoboldImplementationPlan> SavePlanAsync(string taskId, PlanStatus status = PlanStatus.InProgress, string file = "src/api.py")
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = _project.Id, TaskId = taskId, TaskDescription = "t", Status = status,
            Steps = [new ImplementationStep { Index = 1, Title = "One", FilesToModify = [file] }]
        };
        await _plans.SavePlanAsync(plan);
        return plan;
    }

    private Task<HashSet<string>> InUseFor(string taskId) => _shared.GetFilesInUseAsync(_project.Id, taskId);

    /// <summary>Tells the test each call began; then answers with text only, or marks step 1 completed first.</summary>
    private sealed class Model(Func<string, CancellationToken, Task> called, bool completes) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            await called(JsonSerializer.Serialize(messages), cancellationToken);
            return completes && _calls++ == 0
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        // Writes the step's file first: its evidence (TASK-283)
                        new ContentBlock
                        {
                            Type = "tool_use", Id = "w", Name = "append_to_file",
                            Input = new Dictionary<string, object> { ["file_path"] = "src/api.py", ["content"] = "y = 2\n" }
                        },
                        new ContentBlock
                        {
                            Type = "tool_use", Id = "c", Name = "update_plan_step",
                            Input = new Dictionary<string, object> { ["step_index"] = 1, ["status"] = "completed", ["output"] = "ok" }
                        }
                    ]
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // --- whose files are in use ---------------------------------------------------------------------

    [Fact]
    public async Task Only_other_tasks_plans_in_progress_hold_files()
    {
        string mine = Guid.NewGuid().ToString(), working = Guid.NewGuid().ToString(), failed = Guid.NewGuid().ToString();
        await SavePlanAsync(mine, PlanStatus.InProgress, "src/mine.py");
        await SavePlanAsync(working, PlanStatus.InProgress, "src/theirs.py");
        await SavePlanAsync(failed, PlanStatus.Failed, "src/failed.py");
        foreach (var task in new[] { mine, working, failed })
            _shared.RegisterAgent(Guid.NewGuid().ToString(), _project.Id, task, "coding");
        _shared.RegisterAgent(Guid.NewGuid().ToString(), _project.Id, mine, "coding"); // a parallel batch of the same task

        (await InUseFor(mine)).Should().Equal("src/theirs.py");
        (await InUseFor(working)).Should().Equal("src/mine.py");
    }

    [Fact]
    public async Task The_planner_of_a_retried_task_is_not_told_its_own_files_are_in_use()
    {
        string mine = Guid.NewGuid().ToString(), other = Guid.NewGuid().ToString();
        await SavePlanAsync(mine);
        await SavePlanAsync(other, PlanStatus.InProgress, "src/theirs.py");
        _shared.RegisterAgent(Guid.NewGuid().ToString(), _project.Id, mine, "coding");
        _shared.RegisterAgent(Guid.NewGuid().ToString(), _project.Id, other, "coding");

        var context = await new PlanningContextGatherer(Path.Combine(_dir, "p", "workspace"), _project.Id, mine, "coding", _shared, null)
            .GatherAsync();

        context.FilesInUse.Should().Equal("src/theirs.py");
    }

    // --- how long an agent is at work ----------------------------------------------------------------

    [Fact]
    public async Task A_run_holds_its_files_for_others_and_not_for_itself_until_it_ends_unfinished()
    {
        var drake = NewDrake();
        var tasks = drake.GetAllTasks();
        await SavePlanAsync(tasks[0].Id);
        var others = new List<string>();
        var prompt = "";
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model(async (messages, _) =>
        {
            prompt = messages;
            others.AddRange(await InUseFor(tasks[1].Id));
        }, completes: false));

        await drake.ExecuteTaskAsync(tasks[0], "coding").WaitAsync(Wait);

        others.Should().Contain("src/api.py", "the run was at work on it");
        prompt.Should().Contain("src/api.py").And.NotContain("being modified by another agent");
        tasks[0].Status.Should().Be(TaskStatus.Working, "its step is still open");
        _shared.GetActiveAgents(_project.Id).Should().BeEmpty();
        (await InUseFor(tasks[1].Id)).Should().BeEmpty();
        var stats = await _shared.GetProjectStatisticsAsync(_project.Id);
        (stats.CurrentlyActive, stats.TotalTasksCompleted, stats.TotalTasksFailed).Should().Be((0, 0, 0), "it neither finished nor failed");
    }

    [Fact]
    public async Task A_finished_run_still_records_its_outcome()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        await SavePlanAsync(task.Id);
        var atWork = 0;
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model(async (_, _) =>
            atWork = Math.Max(atWork, (await _shared.GetProjectStatisticsAsync(_project.Id)).CurrentlyActive), completes: true));

        await drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait);

        atWork.Should().Be(1);
        task.Status.Should().Be(TaskStatus.Done, task.ErrorMessage);
        var stats = await _shared.GetProjectStatisticsAsync(_project.Id);
        (stats.CurrentlyActive, stats.TotalTasksCompleted, stats.TotalTasksFailed).Should().Be((0, 1, 0));
    }

    [Fact]
    public async Task A_cancelled_tasks_files_are_free_at_once()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        await SavePlanAsync(task.Id);
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Its model call ends only when the test lets it: the files are free before the run has wound down
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model(async (_, _) => { began.TrySetResult(); await goOn.Task; }, completes: false));
        var run = drake.ExecuteTaskAsync(task, "coding");
        await began.Task.WaitAsync(Wait);

        await drake.CancelTaskAsync(task.Id, "not needed").WaitAsync(Wait);
        var after = _shared.GetActiveAgents(_project.Id);
        goOn.SetResult();
        await run.WaitAsync(Wait);

        after.Should().BeEmpty();
        _shared.GetActiveAgents(_project.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task A_parallel_batch_left_open_is_no_longer_at_work()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        var plan = await SavePlanAsync(task.Id);
        var atWork = 0;
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model((_, _) =>
        {
            atWork = _shared.GetActiveAgents(_project.Id).Count;
            return Task.CompletedTask;
        }, completes: false));

        await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null, CancellationToken.None)
            .WaitAsync(Wait);

        atWork.Should().Be(1);
        _shared.GetActiveAgents(_project.Id).Should().BeEmpty();
    }
}
