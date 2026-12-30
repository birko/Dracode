using System.Collections.Concurrent;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Orchestration.Services;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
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
/// A project's Kobold limit holds when tasks start together, and a person's reassignment stops the task's run (TASK-378).
/// The limit was checked before any of the starting Kobolds counted, and the old run's end wrote over the reassignment.
/// </summary>
public class KoboldPlacesTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private KoboldFactory _kobolds = null!;
    private DrakeFactory _drakes = null!;
    private Project _project = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_places_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "p", "tasks"));
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var config = new KoboldLairConfiguration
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
        };
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _kobolds = new KoboldFactory(_repo, NullLoggerFactory.Instance, config);
        _drakes = new DrakeFactory(_kobolds, providers, config, NullLoggerFactory.Instance, projectRepository: _repo)
        { PlanService = new KoboldPlanService(_dir, projectRepository: _repo, debounceIntervalMs: 0) };

        var tracker = new TaskTracker();
        for (var i = 1; i <= 8; i++)
            tracker.AddTask($"[api-{i}] build endpoint {i}");
        tracker.SaveToFile(TaskFile);
        await File.WriteAllTextAsync(SpecPath, "# p");
        _project = new Project
        {
            Name = "p", OwnerId = "o", Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = SpecPath, Output = Path.Combine(_dir, "p"), TaskFiles = { ["api"] = TaskFile } }
        };
        _project.Agents.Kobold.MaxParallel = 1;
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

    [Fact]
    public async Task Tasks_starting_together_get_no_more_Kobolds_than_the_projects_limit()
    {
        var drake = NewDrake();
        using var start = new Barrier(8);

        var kobolds = await Task.WhenAll(drake.GetAllTasks().Select(task => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return drake.SummonKoboldAsync(task, "coding");
        }, TaskCreationOptions.LongRunning).Unwrap())).WaitAsync(Wait);

        kobolds.Where(k => k != null).Should().ContainSingle();
        _kobolds.GetActiveKoboldCountForProject(_project.Id).Should().Be(1);
    }

    [Fact]
    public void A_place_counts_from_the_check_once_and_is_given_back_when_no_Kobold_takes_it()
    {
        using (_kobolds.TryReservePlace(_project.Id))
        {
            _kobolds.CanCreateKoboldForProject(_project.Id).Should().BeFalse("the place is taken before its Kobold exists");
            _kobolds.TryReservePlace(_project.Id).Should().BeNull();
            _kobolds.CanCreateKoboldForProject("another").Should().BeTrue();
        }
        _kobolds.CanCreateKoboldForProject(_project.Id).Should().BeTrue();

        _project.Agents.Kobold.MaxParallel = 2;
        _repo.Update(_project);
        using var place = _kobolds.TryReservePlace(_project.Id)!;
        place.Fill(() => _kobolds.CreateKobold("ollama", "coding", projectId: _project.Id).AssignTask(Guid.NewGuid(), "t", _project.Id));
        _kobolds.CanCreateKoboldForProject(_project.Id).Should().BeTrue("one Kobold is one of the two places");
    }

    /// <summary>Marks its batch's own step done in its first reply, then ends: the plan is still open to its Kobold.</summary>
    private sealed class StepsModel(ConcurrentDictionary<object, byte> atWork, Action<int> seen) : ILlmProvider
    {
        private int _calls;
        public string Name => "steps";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            atWork[this] = 0;
            seen(atWork.Count);
            await Task.Delay(100, cancellationToken);
            atWork.TryRemove(this, out _);
            if (_calls++ > 0)
                return new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] };
            var step = int.Parse(System.Text.RegularExpressions.Regex.Match(
                System.Text.Json.JsonSerializer.Serialize(messages), @"START WITH: Step (\d+)").Groups[1].Value);
            return new LlmResponse
            {
                StopReason = "tool_use",
                Content =
                [
                    new ContentBlock
                    {
                        Type = "tool_use", Id = $"c{step}", Name = "update_plan_step",
                        Input = new Dictionary<string, object> { ["step_index"] = step, ["status"] = "completed", ["output"] = "ok" }
                    }
                ]
            };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Parallel_batches_take_turns_under_the_limit_and_leave_no_step_out()
    {
        var atWork = new ConcurrentDictionary<object, byte>();
        var most = 0;
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new StepsModel(atWork, n => { lock (atWork) most = Math.Max(most, n); }));
        var drake = NewDrake();
        drake.PlacePollInterval = TimeSpan.FromMilliseconds(20);
        var task = drake.GetAllTasks()[0];
        var plan = new KoboldImplementationPlan
        {
            ProjectId = _project.Id, TaskId = task.Id, TaskDescription = task.Task, Status = PlanStatus.InProgress,
            Steps = [new ImplementationStep { Index = 1, Title = "One" }, new ImplementationStep { Index = 2, Title = "Two" }]
        };
        await _drakes.PlanService!.SavePlanAsync(plan);

        await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null, CancellationToken.None)
            .WaitAsync(Wait);

        most.Should().Be(1, "the limit is one Kobold");
        (await _drakes.PlanService.LoadPlanAsync(_project.Id, task.Id))!.Steps.Select(s => s.Status)
            .Should().Equal(StepStatus.Completed, StepStatus.Completed);
        _kobolds.CanCreateKoboldForProject(_project.Id).Should().BeTrue("a finished batch gives its place back");
    }

    [Fact]
    public async Task A_batch_waiting_for_a_place_ends_with_its_run_and_its_task_is_no_orphan()
    {
        var drake = NewDrake();
        drake.PlacePollInterval = TimeSpan.FromMilliseconds(20);
        var task = drake.GetAllTasks()[0];
        await drake.UpdateTaskWithWalAsync(task, TaskStatus.Working, "coding");
        var plan = new KoboldImplementationPlan
        {
            ProjectId = _project.Id, TaskId = task.Id, TaskDescription = task.Task, Status = PlanStatus.InProgress,
            Steps = [new ImplementationStep { Index = 1, Title = "One" }]
        };
        using var held = _kobolds.TryReservePlace(_project.Id);
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        var working = drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null, run.Token);

        await Task.Delay(100);
        working.IsCompleted.Should().BeFalse("it waits for the place");
        await drake.RecoverOrphanedTasksAsync();
        task.Status.Should().Be(TaskStatus.Working);

        run.Cancel();
        await working.WaitAsync(Wait);
        task.Status.Should().Be(TaskStatus.Working, "a stopped run decides nothing");
    }

    [Fact]
    public async Task Reassigning_a_running_task_stops_its_run_whose_end_does_not_write_over_it()
    {
        var drake = NewDrake();
        var task = drake.GetAllTasks()[0];
        var kobold = (await drake.SummonKoboldAsync(task, "coding"))!;
        await drake.UpdateTaskWithWalAsync(task, TaskStatus.Working, "coding");
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        var tool = new BatchTaskTool(_drakes, new CallerProjects(() => [_project], () => true));

        var reply = await tool.ExecuteAsync("", new Dictionary<string, object>
        {
            ["action"] = "reassign", ["task_id"] = task.Id, ["agent_type"] = "python"
        });

        reply.Should().StartWith("Reassigned task").And.Contain("from coding to python");
        run.IsCancellationRequested.Should().BeTrue();
        _kobolds.GetKobold(kobold.Id).Should().BeNull();

        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Failed);
        await drake.SyncTaskFromKoboldAsync(kobold); // the old run's end

        (task.Status, task.AssignedAgent).Should().Be((TaskStatus.Unassigned, "python"));
        var saved = new TaskTracker();
        saved.LoadFromFile(TaskFile);
        saved.GetTaskById(task.Id)!.AssignedAgent.Should().Be("python");
    }
}
