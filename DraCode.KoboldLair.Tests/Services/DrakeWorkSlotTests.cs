using Birko.AI.Resilience.Services;
using Birko.BackgroundJobs;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-316: with the default limit of one Drake per project, an area that needed its Drake only to wait (a failed task
/// awaiting its retry, a parked task, one given up) took the project's slot, and an area later in the task-file order
/// with ready tasks got no Drake for as long as that lasted. The limit now bounds the Drakes doing work: every area that
/// needs a Drake gets one, and a Drake takes a work slot only to start tasks.
/// </summary>
public class DrakeWorkSlotTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private DrakeFactory _drakes = null!;
    private CycleRunner _cycle = null!;

    private sealed class CycleRunner(ProjectService projects, DrakeFactory drakes)
        : DrakeExecutionService(NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_workslot_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);

        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();

        // A started task's run reaches a local provider that is not there and fails at once: what the tests watch is
        // whether a task was started. Kobolds are not the limit here (10); Drakes are (the default, 1).
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Limits = new AgentLimits { MaxParallelKobolds = 10, MaxParallelDrakes = 1 },
            Planning = new PlanningConfiguration { Enabled = false }, // one model call per started run, not two
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" },
                    Configuration = new() { ["baseUrl"] = "http://127.0.0.1:9" }
                }
            }
        };
        var providerConfig = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        var kobolds = new KoboldFactory(_repo, NullLoggerFactory.Instance, config);
        _drakes = new DrakeFactory(kobolds, providerConfig, config, NullLoggerFactory.Instance, projectRepository: _repo);
        _projects = new ProjectService(_repo, new WyvernFactory(providerConfig, _repo, config),
            NullLogger<ProjectService>.Instance, new GitService(), config);
        _cycle = new CycleRunner(_projects, _drakes);
    }

    public Task DisposeAsync()
    {
        foreach (var project in _projects.GetAllProjects())
            _drakes.RemoveAllDrakesForProject(project.Id);
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Project> ProjectWithAreas(params (string Area, Action<TaskTracker> Fill)[] areas)
    {
        var specPath = Path.Combine(_dir, "p", "specification.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# p");

        var project = new Project
        {
            Name = "p",
            OwnerId = Guid.NewGuid().ToString(),
            Status = ProjectStatus.InProgress,
            ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = specPath }
        };
        foreach (var (area, fill) in areas)
        {
            var taskFile = Path.Combine(_dir, "p", "tasks", $"{area}-tasks.md");
            Directory.CreateDirectory(Path.GetDirectoryName(taskFile)!);
            var tracker = new TaskTracker();
            fill(tracker);
            tracker.SaveToFile(taskFile);
            project.Paths.TaskFiles[area] = taskFile;
        }
        await _repo.AddAsync(project);
        await _repo.SetAgentEnabledAsync(project.Id, "drake", true);
        return project;
    }

    private TaskRecord Read(string area, string tag)
    {
        var tracker = new TaskTracker();
        tracker.LoadFromFile(Path.Combine(_dir, "p", "tasks", $"{area}-tasks.md"));
        return tracker.GetAllTasks().Single(t => TaskTags.Of(t.Task) == tag);
    }

    /// <summary>api-1 failed, its retry not due yet; api-2 waits on it. Nothing in the area can start.</summary>
    private static void WaitingOnAFailure(TaskTracker tracker)
    {
        var api1 = tracker.AddTask("[api-1] build the users endpoint");
        var api2 = tracker.AddTask("[api-2] build the orders endpoint (depends on: api-1)");
        tracker.UpdateTask(api1, TaskStatus.Failed);
        tracker.SetError(api1, "connection reset by peer", category: ErrorClassifier.ErrorCategory.Transient);
        api1.NextRetryAt = DateTime.UtcNow.AddHours(1);
        tracker.UpdateTask(api2, TaskStatus.BlockedByFailure);
    }

    [Fact]
    public async Task An_area_with_ready_work_starts_while_another_area_only_waits_on_a_failed_task()
    {
        var project = await ProjectWithAreas(
            ("api", WaitingOnAFailure),
            ("web", tracker => tracker.AddTask("[web-1] build the home page")));

        await _cycle.RunAsync();

        _drakes.GetDrakesByProject(project.Id).Should().HaveCount(2,
            "the waiting area keeps its Drake for recovery (TASK-287), and the ready area gets one");
        Read("web", "web-1").Status.Should().NotBe(TaskStatus.Unassigned, "the ready task was started");
        _drakes.HoldsWorkSlot("p:api").Should().BeFalse("an area only waiting holds no work slot");
    }

    [Fact]
    public async Task The_waiting_area_still_gets_its_failed_task_retried()
    {
        var project = await ProjectWithAreas(
            ("api", WaitingOnAFailure),
            ("web", tracker => tracker.AddTask("[web-1] build the home page")));
        await _cycle.RunAsync();

        // The backoff passes
        var apiFile = Path.Combine(_dir, "p", "tasks", "api-tasks.md");
        var tracker = new TaskTracker();
        tracker.LoadFromFile(apiFile);
        tracker.GetAllTasks().Single(t => TaskTags.Of(t.Task) == "api-1").NextRetryAt = DateTime.UtcNow.AddSeconds(-1);
        tracker.SaveToFile(apiFile);
        await _drakes.GetDrake("p:api")!.ReloadTasksFromFileAsync();

        var job = new FailureRecoveryJob(NullLogger<FailureRecoveryJob>.Instance, _repo, _projects,
            new ProviderCircuitBreaker(), _drakes);
        await job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));

        Read("api", "api-1").Status.Should().Be(TaskStatus.Unassigned, "failure recovery reached the waiting area's Drake");
    }

    [Fact]
    public async Task Two_areas_with_ready_work_start_one_at_a_time_under_a_limit_of_one()
    {
        await ProjectWithAreas(
            ("api", tracker => tracker.AddTask("[api-1] build the users endpoint")),
            ("web", tracker => tracker.AddTask("[web-1] build the home page")));

        await _cycle.RunAsync();

        new[] { Read("api", "api-1").Status, Read("web", "web-1").Status }
            .Count(s => s == TaskStatus.Unassigned).Should().Be(1, "the project's Drake limit bounds the areas working at once");
    }

    // --- The slot itself ---

    [Fact]
    public async Task A_slot_is_held_once_reused_and_freed_by_release_or_removal()
    {
        var project = await ProjectWithAreas(
            ("api", tracker => tracker.AddTask("[api-1] a")),
            ("web", tracker => tracker.AddTask("[web-1] b")));
        _drakes.CreateDrake(taskFilePath: project.Paths.TaskFiles["api"], drakeName: "p:api",
            specificationPath: project.Paths.Specification, projectId: project.Id);
        _drakes.CreateDrake(taskFilePath: project.Paths.TaskFiles["web"], drakeName: "p:web",
            specificationPath: project.Paths.Specification, projectId: project.Id);

        _drakes.TryHoldWorkSlot("p:api").Should().BeTrue();
        _drakes.TryHoldWorkSlot("p:api").Should().BeTrue("a Drake holding the slot keeps it");
        _drakes.TryHoldWorkSlot("p:web").Should().BeFalse("the project's one slot is taken");

        _drakes.ReleaseWorkSlot("p:api");
        _drakes.TryHoldWorkSlot("p:web").Should().BeTrue();

        await _drakes.RemoveDrakeAsync("p:web");
        _drakes.TryHoldWorkSlot("p:api").Should().BeTrue("a removed Drake's slot is free");

        // A Drake made again for the area starts without a slot: the removed one's is not carried over to it
        _drakes.CreateDrake(taskFilePath: project.Paths.TaskFiles["web"], drakeName: "p:web",
            specificationPath: project.Paths.Specification, projectId: project.Id);
        _drakes.TryHoldWorkSlot("p:web").Should().BeFalse("p:api holds the project's one slot");
    }
}
