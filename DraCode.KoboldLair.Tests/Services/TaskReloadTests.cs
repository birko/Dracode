using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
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
/// TASK-292 (CR-20, CR-21, CR-22): a Drake's task state is not lost or doubled around a reload, a removal or a finish.
/// A reload used to clear the tracker and load new <see cref="TaskRecord"/> objects, so a handler holding a task across a
/// model call (a Wyvern split) changed a detached copy, and a change still in the 2 s save debounce was read back from
/// the older file. A removed Drake was never closed, so its late debounced save could write over its successor's file.
/// The monitor and the executor could both complete one finished Kobold. Now a reload updates the tracked objects in
/// place after writing a pending save, a removed Drake is flushed and refuses later writes (a project reset closes it
/// without writing), one sync runs at a time per task, and the monitor leaves a live run's finish to that run.
/// </summary>
public class TaskReloadTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private DrakeFactory _drakes = null!;
    private const string ProjectId = "proj-reload";
    private const string ApiTask = "[api-1] Create the auth API (src/api/auth.ts): login, logout, refresh, password reset (depends on: db-1)";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reload_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in with email and password.");
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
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
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, config);
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(_kobolds, providers, config, NullLoggerFactory.Instance, projectRepository: projects);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private string TaskFile => Path.Combine(_dir, "tasks", "backend-tasks.md");

    private static async Task<TaskTracker> FromFile(string file)
    {
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(file);
        return tracker;
    }

    // --- the tracker reloads in place ---------------------------------------------------------------

    [Fact]
    public async Task A_reload_keeps_each_tracked_task_object_and_takes_its_fields_from_the_file()
    {
        var tracker = new TaskTracker();
        var api = tracker.AddTask("[api-1] Write the users endpoint");
        await tracker.SaveToFileAsync(TaskFile);

        var other = await FromFile(TaskFile);
        other.SetPriority(other.GetTaskById(api.Id)!, TaskPriority.High);
        other.AddTask("[api-2] Write the orders endpoint");
        await other.SaveToFileAsync(TaskFile);

        var count = await tracker.ReloadFromFileAsync(TaskFile);

        count.Should().Be(2);
        tracker.GetTaskById(api.Id).Should().BeSameAs(api, "a handler holding the task still holds the tracked one");
        api.Priority.Should().Be(TaskPriority.High);
        tracker.GetAllTasks().Select(t => t.Task).Should().Equal("[api-1] Write the users endpoint", "[api-2] Write the orders endpoint");
    }

    [Fact]
    public async Task An_unreadable_task_file_leaves_the_tracker_as_it_was()
    {
        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] Write the users endpoint");
        await tracker.SaveToFileAsync(TaskFile);
        File.WriteAllText(Path.ChangeExtension(TaskFile, ".json"), "");

        var reload = () => tracker.ReloadFromFileAsync(TaskFile);

        await reload.Should().ThrowAsync<TaskFileUnreadableException>();
        tracker.GetAllTasks().Should().ContainSingle("the tracker was cleared before the load used to throw");
    }

    // --- a Drake's reload -----------------------------------------------------------------------------

    [Fact]
    public async Task A_change_waiting_in_the_save_debounce_survives_a_reload()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Write the users endpoint");
        var drake = new Drake(_kobolds, tracker, TaskFile, "ollama", projectId: ProjectId);
        await drake.SaveTasksToFileAsync();

        tracker.SetPriority(task, TaskPriority.Critical);
        drake.UpdateTasksFile(); // debounced: not written for 2 s
        await drake.ReloadTasksFromFileAsync();

        tracker.GetTaskById(task.Id)!.Priority.Should().Be(TaskPriority.Critical);
        (await FromFile(TaskFile)).GetTaskById(task.Id)!.Priority.Should().Be(TaskPriority.Critical);
    }

    /// <summary>Answers every call with one reply, after running <see cref="During"/> (here: a reload).</summary>
    private sealed class ReloadingProvider(string reply) : ILlmProvider
    {
        public Func<Task>? During { get; set; }
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            if (During != null)
                await During();
            return new LlmResponse
            {
                StopReason = "end_turn",
                Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private const string SplitReply = """
        { "action": "split", "reason": "four endpoints at once",
          "remaining": "Wire the auth routes into src/api/auth.ts",
          "subtasks": [ { "title": "Login and logout", "description": "src/api/login.ts. Exports: login, logout" },
                        { "title": "Refresh and reset", "description": "src/api/refresh.ts. Exports: refresh, reset" } ] }
        """;

    [Fact]
    public async Task A_split_settled_while_the_area_reloads_narrows_the_original_task()
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var tracker = new TaskTracker();
        var db1 = tracker.AddTask("[db-1] Create the users table");
        tracker.UpdateTask(db1, TaskStatus.Done, "sql");
        var task = tracker.AddTask(ApiTask);
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        var drake = new Drake(_kobolds, tracker, TaskFile, "ollama", projectId: ProjectId, planService: plans);
        var provider = new ReloadingProvider(SplitReply);
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        drake.SetWyvern(new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, options), "canned",
            new Dictionary<string, string>(), options, _dir));
        await drake.SaveTasksToFileAsync();

        // The task's run, as Drake's executor registers it; it stops when cancelled
        await plans.SavePlanAsync(new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = task.Id, TaskDescription = ApiTask, Status = PlanStatus.InProgress,
            Steps = [new ImplementationStep { Index = 1, Title = "Login endpoint", Status = StepStatus.InProgress }]
        });
        var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => drake.EndRun(task.Id, run));

        // The area's cycle reloads the task file while Wyvern is still answering
        provider.During = async () => await drake.ReloadTasksFromFileAsync();

        await drake.HandleEscalationAsync(new EscalationAlert
        {
            Id = "esc-reload-1", ProjectId = ProjectId, TaskId = task.Id, Type = EscalationType.NeedsSplit,
            Summary = "too much for one task",
            ReflectionHistory = [new ReflectionEntry { Blockers = "four endpoints do not fit" }]
        });

        var original = tracker.GetTaskById(task.Id)!;
        original.Task.Should().StartWith("[api-1] Wire the auth routes into src/api/auth.ts",
            "the split narrows the tracked task, not a copy the reload replaced");
        original.Dependencies.Should().Contain(["api-1-s1", "api-1-s2"]);
        (await FromFile(TaskFile)).GetTaskById(task.Id)!.Task.Should().StartWith("[api-1] Wire the auth routes");
    }

    // --- removing a Drake ---------------------------------------------------------------------------

    private async Task<(Drake Drake, TaskRecord Task)> FactoryDrake()
    {
        var seed = new TaskTracker();
        seed.AddTask("[api-1] Write the users endpoint");
        await seed.SaveToFileAsync(TaskFile);
        var drake = _drakes.CreateDrake(TaskFile, "shop:backend", projectId: ProjectId);
        await drake.ReloadTasksFromFileAsync();
        return (drake, drake.GetAllTasks().Single());
    }

    [Fact]
    public async Task Removing_a_Drake_writes_its_pending_save_and_it_writes_nothing_after()
    {
        var (drake, task) = await FactoryDrake();
        task.Priority = TaskPriority.High;
        drake.UpdateTasksFile(); // debounced

        (await _drakes.RemoveDrakeAsync("shop:backend")).Should().BeTrue();
        (await FromFile(TaskFile)).GetAllTasks().Single().Priority.Should().Be(TaskPriority.High, "the pending save was flushed");

        task.Priority = TaskPriority.Low;
        await drake.SaveTasksToFileAsync(); // a handler still running on the removed Drake
        (await FromFile(TaskFile)).GetAllTasks().Single().Priority.Should().Be(TaskPriority.High,
            "a removed Drake does not write over its successor's file");
        _drakes.GetDrake("shop:backend").Should().BeNull();
    }

    [Fact]
    public async Task A_project_reset_closes_its_Drakes_without_writing_their_tasks_back()
    {
        var (drake, task) = await FactoryDrake();
        task.Priority = TaskPriority.High;
        drake.UpdateTasksFile();

        _drakes.RemoveAllDrakesForProject(ProjectId).Should().Be(1);
        await drake.SaveTasksToFileAsync();
        await Task.Delay(2500); // past the debounce: the queued save was dropped

        (await FromFile(TaskFile)).GetAllTasks().Single().Priority.Should().Be(TaskPriority.Normal);
    }

    // --- one completion per finished Kobold ---------------------------------------------------------

    private Kobold Finished(TaskRecord task)
    {
        var kobold = _kobolds.CreateKobold("ollama", "csharp", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);
        return kobold;
    }

    [Fact]
    public async Task The_monitor_leaves_a_live_runs_finished_Kobold_to_that_run()
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Write the users endpoint");
        tracker.UpdateTask(task, TaskStatus.Working, "csharp");
        var drake = new Drake(_kobolds, tracker, TaskFile, "ollama", projectId: ProjectId);
        var kobold = Finished(task);
        var map = (System.Collections.Concurrent.ConcurrentDictionary<string, Guid>)typeof(Drake)
            .GetField("_taskToKoboldMap", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(drake)!;
        map[task.Id] = kobold.Id;
        drake.BeginRun(task.Id, new CancellationTokenSource());

        await drake.MonitorTasksAsync();

        task.Status.Should().Be(TaskStatus.Working, "the run's own final sync, with its worktree, finishes it");
    }

    private static bool PosixShell => !VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task Two_syncs_of_one_finished_Kobold_run_its_verification_once()
    {
        if (!PosixShell) return;
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Write the users endpoint");
        tracker.UpdateTask(task, TaskStatus.Working, "csharp");
        var drake = new Drake(_kobolds, tracker, TaskFile, "ollama", projectId: ProjectId);
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new WyrmRecommendation
            {
                VerificationSteps =
                [
                    new VerificationStepDefinition
                    {
                        CheckType = "build", Command = "sleep 1; echo ran >> verified.txt", Priority = "Critical",
                        SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Build"
                    }
                ]
            });
        var kobold = Finished(task);

        await Task.WhenAll(drake.SyncTaskFromKoboldAsync(kobold), drake.SyncTaskFromKoboldAsync(kobold));

        task.Status.Should().Be(TaskStatus.Done);
        File.ReadAllLines(Path.Combine(_workspace, "verified.txt")).Should().ContainSingle("one completion, one check");
    }
}
