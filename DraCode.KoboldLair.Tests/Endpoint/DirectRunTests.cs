using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Models.WebSocket;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// Runs started directly, through the API or <c>/kobold</c> (TASK-384), with a scripted model: each ends, however its work
/// ended; a task is run once whoever starts it; an ad-hoc run's work is on its branch before the run reads complete.
/// </summary>
public class DirectRunTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(90); // git is slow on a busy machine
    private static readonly KoboldCaller Admin = new(null, true, null, null);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-direct-{Guid.NewGuid():N}"[..24]);
    private readonly RunEvents _events = new();
    private SqlProjectRepository _repo = null!;
    private KoboldLairConfiguration _config = null!;
    private ProviderConfigurationService _providers = null!;
    private KoboldFactory _kobolds = null!;
    private DrakeFactory _drakes = null!;
    private Project _project = null!;

    private string TaskFile => Path.Combine(_dir, "p", "tasks", "api-tasks.md");
    private string Cwd => Path.Combine(_dir, "repo");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "p", "tasks"));
        Directory.CreateDirectory(Cwd);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var spec = Path.Combine(_dir, "p", "specification.md");
        await File.WriteAllTextAsync(spec, "# p");
        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] build the users endpoint");
        tracker.AddTask("[api-2] build the orders endpoint");
        tracker.SaveToFile(TaskFile);
        _project = new Project
        {
            Name = "p", OwnerId = "o", Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = spec, Output = Path.Combine(_dir, "p"), TaskFiles = { ["api"] = TaskFile } }
        };
        _project.Agents.Kobold.MaxParallel = 4;
        await _repo.AddAsync(_project);
    }

    public Task DisposeAsync()
    {
        _drakes?.RemoveAllDrakesForProject(_project.Id);
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal); // git's objects are read-only
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }

    private void Build(bool planning, string mode = "sequential", int maxIterations = 100)
    {
        _config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Planning = new() { Enabled = planning, ExecutionMode = mode, HandoffNotes = false },
            Iterations = new() { MaxKoboldIterations = maxIterations },
            Providers = [new ProviderConfig
            {
                Name = "ollama", Type = "ollama", DefaultModel = "m1",
                IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"], Configuration = [],
            }],
        };
        _providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance, Options.Create(_config),
            Path.Combine(_dir, "user-settings.json"));
        _kobolds = new KoboldFactory(_repo, NullLoggerFactory.Instance, _config, runEventSource: _events);
        _drakes = new DrakeFactory(_kobolds, _providers, _config, NullLoggerFactory.Instance, projectRepository: _repo)
        { PlanService = new KoboldPlanService(_dir, projectRepository: _repo, debounceIntervalMs: 0) };
    }

    private ProjectRunModeHandler ProjectRuns() =>
        new(_repo, _drakes, _events, NullLogger<ProjectRunModeHandler>.Instance, Options.Create(_config));

    private AdHocRunModeHandler AdHocRuns() =>
        new(_kobolds, new GitService(), _providers, _events, NullLogger<AdHocRunModeHandler>.Instance, Options.Create(_config));

    private KoboldRunRequest TaskRun(TaskRecord task) => new() { Mode = "project", ProjectId = _project.Id, TaskId = task.Id };

    private List<TaskRecord> Tasks()
    {
        var tracker = new TaskTracker();
        tracker.LoadFromFile(TaskFile);
        return tracker.GetAllTasks();
    }

    private sealed class Model(Func<int, List<Message>, Task<LlmResponse>> script) : ILlmProvider
    {
        private int _calls;
        public int Calls => _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => script(Interlocked.Increment(ref _calls), messages);

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Says(string text) =>
        new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = text }] };

    private static LlmResponse Uses(string tool, int id, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = $"c{id}", Name = tool, Input = input }]
    };

    /// <summary>Every event of the run until it ends; fails when it never does.</summary>
    private static async Task<List<KoboldRunEvent>> UntilEndedAsync(ChannelReader<KoboldRunEvent> reader)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var events = new List<KoboldRunEvent>();
        await foreach (var evt in reader.ReadAllAsync(timeout.Token))
            events.Add(evt);
        return events;
    }

    private static void OneEnd(List<KoboldRunEvent> events) =>
        events.Where(e => e is RunCompletedEvent or RunErrorEvent).Should().ContainSingle().Which.Should().BeSameAs(events[^1]);

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            watch.Elapsed.Should().BeLessThan(Wait);
            await Task.Delay(20);
        }
    }

    // --- project runs ---

    [Fact]
    public async Task A_run_whose_planning_fails_ends_with_the_reason()
    {
        Build(planning: true);
        var model = new Model((_, _) => Task.FromResult(LlmResponse.Error("429 Too Many Requests", LlmFailure.FromStatusCode(429, null))));
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => model);
        var runId = Guid.NewGuid();
        using var watching = _events.Subscribe(runId, out var reader);

        await ProjectRuns().StartAsync(TaskRun(Tasks()[0]), runId, Admin, CancellationToken.None);

        var events = await UntilEndedAsync(reader);
        OneEnd(events);
        events[^1].Should().BeOfType<RunErrorEvent>().Which.Message.Should().Contain("Planning failed");
        events[^1].TaskId.Should().Be(Tasks()[0].Id);
    }

    [Fact]
    public async Task A_running_task_is_not_started_again_and_the_areas_other_tasks_run_through_the_same_Drake()
    {
        Build(planning: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(async (_, _) => { await release.Task; return Says("Done."); });
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => model);
        var (first, second) = (Tasks()[0], Tasks()[1]);
        var handler = ProjectRuns();
        var (runId, otherId) = (Guid.NewGuid(), Guid.NewGuid());
        using var watching = _events.Subscribe(runId, out var reader);
        using var watchingOther = _events.Subscribe(otherId, out var otherReader);

        await handler.StartAsync(TaskRun(first), runId, Admin, CancellationToken.None);
        await Until(() => model.Calls == 1);
        var drake = _drakes.GetDrake("p:api")!;
        drake.Should().NotBeNull("it is the pipeline's Drake of the area");
        var running = drake.GetAllTasks().Single(t => t.Id == first.Id);

        // The pipeline's cycle comes round: its reload, orphan recovery and a start of what is ready. The file may be behind
        await drake.UpdateTasksFileAsync();
        var behind = new TaskTracker();
        behind.LoadFromFile(TaskFile);
        behind.UpdateTask(behind.GetTaskById(first.Id)!, TaskStatus.Unassigned);
        behind.SaveToFile(TaskFile);
        await drake.ReloadTasksFromFileAsync();
        running.Status.Should().NotBe(TaskStatus.Unassigned);
        drake.GetUnassignedTasks().Select(t => t.Task.Id).Should().Equal(second.Id);

        var again = () => handler.StartAsync(TaskRun(first), Guid.NewGuid(), Admin, CancellationToken.None);
        await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not an unassigned, ready task*");
        await handler.StartAsync(TaskRun(second), otherId, Admin, CancellationToken.None);
        await Until(() => model.Calls == 2);
        running.Status.Should().NotBe(TaskStatus.Unassigned, "a start resets no running task");
        _drakes.GetActiveDrakeCountForProject(_project.Id).Should().Be(1);

        release.SetResult();
        (await UntilEndedAsync(reader))[^1].Should().BeOfType<RunCompletedEvent>();
        (await UntilEndedAsync(otherReader))[^1].Should().BeOfType<RunCompletedEvent>();
        drake.GetAllTasks().Should().OnlyContain(t => t.Status == TaskStatus.Done);
        model.Calls.Should().Be(2);
        await Until(() => _drakes.GetDrake("p:api") == null);
    }

    [Fact]
    public async Task Of_two_starts_of_one_task_at_once_only_the_first_runs_it()
    {
        Build(planning: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(async (_, _) => { await release.Task; return Says("Done."); });
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => model);
        using var hold = _drakes.HoldDrake("p:api", () => _drakes.CreateDrake(TaskFile, "p:api", projectId: _project.Id));
        var task = hold.Drake.GetAllTasks()[0];

        var runs = new[] { hold.Drake.ExecuteTaskAsync(task, "coding"), hold.Drake.ExecuteTaskAsync(task, "coding") };
        var refused = await await Task.WhenAny(runs).WaitAsync(Wait);
        hold.Drake.IsTaskClaimed(task.Id).Should().BeTrue();
        await Until(() => model.Calls == 1);

        // Nor does a task whose status is not the running one yet, or no longer, start beside its own run
        var status = task.Status;
        task.Status = TaskStatus.Unassigned;
        var beside = hold.Drake.ExecuteTaskAsync(task, "coding");
        (await Task.WhenAny(beside, Task.Delay(2000))).Should().BeSameAs(beside);
        (await beside).Should().BeNull();
        task.Status = status;
        release.SetResult();
        await Task.WhenAll(runs).WaitAsync(Wait);

        refused.Should().BeNull();
        runs.Count(r => r.Result != null).Should().Be(1);
        model.Calls.Should().Be(1);
        hold.Drake.IsTaskClaimed(task.Id).Should().BeFalse();
        (await hold.Drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait)).Should().BeNull("it is done, no longer waiting to be started");
    }

    private sealed class Pipeline(ProjectService projects, DrakeFactory drakes) : DrakeExecutionService(
        NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public async Task CycleAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    [Fact]
    public async Task The_pipeline_neither_removes_a_Drake_a_direct_run_holds_nor_finishes_its_project()
    {
        Build(planning: false);
        await _repo.SetAgentEnabledAsync(_project.Id, "drake", true);
        var projects = new ProjectService(_repo, new WyvernFactory(_providers, _repo, _config), NullLogger<ProjectService>.Instance,
            new GitService(), _config);
        var pipeline = new Pipeline(projects, _drakes);
        var hold = _drakes.HoldDrake("p:api", () => _drakes.CreateDrake(TaskFile, "p:api", projectId: _project.Id));
        foreach (var task in hold.Drake.GetAllTasks())
            await hold.Drake.UpdateTaskWithWalAsync(task, TaskStatus.Done, "coding");
        await hold.Drake.UpdateTasksFileAsync();

        await pipeline.CycleAsync().WaitAsync(Wait);
        _drakes.GetDrake("p:api").Should().BeSameAs(hold.Drake);
        projects.GetProject(_project.Id)!.Status.Should().Be(ProjectStatus.InProgress, "the run's work is not committed yet");
        (await _drakes.RemoveDrakeAsync("p:api")).Should().BeFalse();

        hold.Dispose();
        await pipeline.CycleAsync().WaitAsync(Wait);
        _drakes.GetDrake("p:api").Should().BeNull();
        projects.GetProject(_project.Id)!.Status.Should().Be(ProjectStatus.AwaitingVerification);
    }

    [Fact]
    public async Task A_run_worked_in_parallel_reports_its_batches_and_ends_once()
    {
        Build(planning: true, mode: "parallel");
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model((call, messages) =>
        {
            if (call > 1)
                return Task.FromResult(Says("Done."));
            var step = int.Parse(Regex.Match(System.Text.Json.JsonSerializer.Serialize(messages), @"START WITH: Step (\d+)").Groups[1].Value);
            return Task.FromResult(Uses("update_plan_step", step, new() { ["step_index"] = step, ["status"] = "completed", ["output"] = "ok" }));
        }));
        var task = Tasks()[0];
        await _drakes.PlanService!.SavePlanAsync(new KoboldImplementationPlan
        {
            ProjectId = _project.Id, TaskId = task.Id, TaskDescription = task.Task, Status = PlanStatus.InProgress,
            Steps = [new ImplementationStep { Index = 1, Title = "One" }, new ImplementationStep { Index = 2, Title = "Two" }]
        });
        var runId = Guid.NewGuid();
        using var watching = _events.Subscribe(runId, out var reader);

        await ProjectRuns().StartAsync(TaskRun(task), runId, Admin, CancellationToken.None);

        var events = await UntilEndedAsync(reader);
        OneEnd(events);
        events.OfType<PlanStepUpdatedEvent>().Where(e => e.Status == StepStatus.Completed).Select(e => e.StepIndex).Distinct()
            .Should().HaveCount(2, "each batch reports its step under the run's id");
        events[^1].Should().BeOfType<RunCompletedEvent>().Which.Should().Match<RunCompletedEvent>(e => e.CompletedSteps == 2 && e.TotalSteps == 2);
    }

    // --- turns ---

    [Theory]
    [InlineData("project")]
    [InlineData("adhoc")]
    public async Task A_run_takes_the_configured_number_of_turns(string mode)
    {
        Build(planning: false, maxIterations: 3);
        File.WriteAllText(Path.Combine(Cwd, "a.py"), "print(1)");
        var model = new Model((call, _) => Task.FromResult(Uses("list_files", call, new() { ["directory"] = "." })));
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => model);
        var runId = Guid.NewGuid();
        using var watching = _events.Subscribe(runId, out var reader);

        if (mode == "project")
            await ProjectRuns().StartAsync(TaskRun(Tasks()[0]), runId, Admin, CancellationToken.None);
        else
            await AdHocRuns().StartAsync(new KoboldRunRequest { Cwd = Cwd, Prompt = "look around" }, runId, Admin, CancellationToken.None);

        (await UntilEndedAsync(reader))[^1].Should().BeOfType<RunErrorEvent>();
        model.Calls.Should().Be(3);
    }

    // --- ad-hoc runs ---

    private async Task<(AdHocRunModeHandler Handler, string Worktree, KoboldRunEvent End)> AdHocAsync(Action<string> work, bool throws = false)
    {
        Build(planning: false);
        File.WriteAllText(Path.Combine(Cwd, "a.py"), "print(1)");
        var runId = Guid.NewGuid();
        var worktree = AdHocRunModeHandler.WorktreePath(Cwd, runId);
        using var _ = KoboldLairAgentFactory.UseProviders((_, _) => new Model((_, _) =>
        {
            work(worktree);
            return throws ? throw new InvalidOperationException("the model went away") : Task.FromResult(Says("Done."));
        }));
        using var watching = _events.Subscribe(runId, out var reader);
        var handler = AdHocRuns();

        await handler.StartAsync(new KoboldRunRequest { Cwd = Cwd, Prompt = "make it" }, runId, Admin, CancellationToken.None);

        using var timeout = new CancellationTokenSource(Wait);
        KoboldRunEvent evt;
        do evt = await reader.ReadAsync(timeout.Token);
        while (evt is not (RunCompletedEvent or RunErrorEvent));
        // Read at the very moment the run reads ended
        CommittedAtEnd = await new GitService().HasUncommittedChangesAsync(worktree) == false;
        handler.GetRun(runId)!.Status.Should().Be(evt is RunCompletedEvent ? "Done" : "Failed");
        (await UntilEndedAsync(reader)).Should().BeEmpty("the end is the run's last event");
        await Until(() => _kobolds.TotalKobolds == 0); // its Kobold is not kept
        return (handler, worktree, evt);
    }

    private bool CommittedAtEnd { get; set; }

    [Fact]
    public async Task An_ad_hoc_runs_work_is_committed_before_the_run_reads_complete()
    {
        var (_, worktree, end) = await AdHocAsync(w => File.WriteAllText(Path.Combine(w, "made.txt"), "x"));

        end.Should().BeOfType<RunCompletedEvent>();
        CommittedAtEnd.Should().BeTrue();
        File.Exists(Path.Combine(worktree, "made.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task An_ad_hoc_runs_work_that_cannot_be_committed_is_kept_and_the_run_says_where()
    {
        var gitLock = "";
        var (_, worktree, end) = await AdHocAsync(w =>
        {
            File.WriteAllText(Path.Combine(w, "made.txt"), "x");
            gitLock = Path.Combine(Cwd, ".git", "worktrees", Path.GetFileName(w), "index.lock");
            File.WriteAllText(gitLock, "");
        });

        end.Should().BeOfType<RunErrorEvent>().Which.Message.Should().Contain("could not be committed").And.Contain(worktree);
        File.Exists(Path.Combine(worktree, "made.txt")).Should().BeTrue();
        var git = new GitService();
        File.Delete(gitLock);

        // Nor is it pruned with the old runs of this folder while its work is in no commit
        Directory.SetLastWriteTimeUtc(worktree, DateTime.UtcNow.AddDays(-30));
        (await AdHocRunModeHandler.CleanupStaleWorktreesAsync(Cwd, git, TimeSpan.FromDays(7), DateTime.UtcNow)).Should().Be(0);
        await git.StageAllAsync(worktree);
        (await git.CommitChangesAsync(worktree, "mine")).Should().Be(CommitResult.Committed);
        Directory.SetLastWriteTimeUtc(worktree, DateTime.UtcNow.AddDays(-30));
        (await AdHocRunModeHandler.CleanupStaleWorktreesAsync(Cwd, git, TimeSpan.FromDays(7), DateTime.UtcNow)).Should().Be(1);
    }

    [Fact]
    public async Task An_ad_hoc_run_whose_Kobold_breaks_keeps_what_it_wrote()
    {
        var (_, worktree, end) = await AdHocAsync(w => File.WriteAllText(Path.Combine(w, "made.txt"), "x"), throws: true);

        end.Should().BeOfType<RunErrorEvent>();
        File.Exists(Path.Combine(worktree, "made.txt")).Should().BeTrue();
        CommittedAtEnd.Should().BeTrue();
    }

    [Theory]
    [InlineData("bin")]
    [InlineData("node_modules")]
    [InlineData(".koboldlair")]
    public void The_agent_type_is_read_from_the_folders_files_wherever_the_folder_lies(string parent)
    {
        var cwd = Path.Combine(_dir, parent, "app");
        Directory.CreateDirectory(Path.Combine(cwd, "bin"));
        File.WriteAllText(Path.Combine(cwd, "a.py"), "print(1)");
        File.WriteAllText(Path.Combine(cwd, "bin", "x.cs"), "");
        File.WriteAllText(Path.Combine(cwd, "bin", "y.cs"), "");

        AdHocRunModeHandler.DetectAgentType(cwd).Should().Be("python", "its own bin folder is still left out");
    }

    [Fact]
    public void A_subfolder_that_cannot_be_read_is_passed_over()
    {
        File.WriteAllText(Path.Combine(Cwd, "a.py"), "print(1)");
        var closed = Path.Combine(Cwd, "closed");
        Directory.CreateDirectory(closed);
        Access(closed, open: false);
        try
        {
            AdHocRunModeHandler.DetectAgentType(Cwd).Should().Be("python");
        }
        finally
        {
            Access(closed, open: true);
        }
    }

    private static void Access(string folder, bool open)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(folder, open ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.None);
            return;
        }
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        if (open) security.RemoveAccessRule(rule);
        else security.AddAccessRule(rule);
        info.SetAccessControl(security);
    }
}
