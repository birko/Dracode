using System.Collections.Concurrent;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-321: a project's work awaited every area's runs, and a cycle skips a project still at work (TASK-290), so a task
/// ready in one area waited for another area's slowest run. Each area's work now goes on by itself and is not started
/// again while it runs, so a Drake's reload never runs beside its own runs; a Drake at work is never removed, and the
/// project's completion waits for its areas.
/// </summary>
public class AreaWorkTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private DrakeFactory _drakes = null!;

    /// <summary>Records each area's work as it starts; the api area's is held open until released.</summary>
    private sealed class HeldAreaRunner(ProjectService projects, DrakeFactory drakes)
        : DrakeExecutionService(NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public readonly TaskCompletionSource ReleaseApi = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> Started = new();

        /// <summary>Holds the project's own work, before it starts its areas, until completed.</summary>
        public TaskCompletionSource ProjectGate { get; set; } = CompletedGate();

        private static TaskCompletionSource CompletedGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gate.SetResult();
            return gate;
        }

        public Task CycleAsync() => ExecuteCycleAsync(CancellationToken.None);

        protected override async Task ProcessProjectAsync(Project project, CancellationToken cancellationToken)
        {
            await ProjectGate.Task;
            await base.ProcessProjectAsync(project, cancellationToken);
        }

        public int StartedCount(string drakeName) => Started.Count(n => n == drakeName);

        protected override async Task ProcessDrakeTasksAsync(Drake drake, string drakeName, Project project,
            CancellationToken cancellationToken)
        {
            Started.Enqueue(drakeName);
            if (drakeName.EndsWith(":api", StringComparison.Ordinal))
                await ReleaseApi.Task;
        }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_areawork_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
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
        _drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: _repo);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config),
            NullLogger<ProjectService>.Instance, new GitService(), config);
    }

    public Task DisposeAsync()
    {
        foreach (var project in _projects.GetAllProjects())
            _drakes.RemoveAllDrakesForProject(project.Id);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>A project "p" with two areas, api and web, each with a ready task.</summary>
    private async Task<Project> TwoAreas()
    {
        var specPath = Path.Combine(_dir, "p", "specification.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# p");
        var project = new Project
        {
            Name = "p", OwnerId = Guid.NewGuid().ToString(),
            Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = specPath }
        };
        foreach (var area in new[] { "api", "web" })
        {
            var taskFile = Path.Combine(_dir, "p", "tasks", $"{area}-tasks.md");
            Directory.CreateDirectory(Path.GetDirectoryName(taskFile)!);
            var tracker = new TaskTracker();
            tracker.AddTask($"[{area}-1] build the {area}");
            tracker.SaveToFile(taskFile);
            project.Paths.TaskFiles[area] = taskFile;
        }
        await _repo.AddAsync(project);
        await _repo.SetAgentEnabledAsync(project.Id, "drake", true);
        return project;
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task An_area_runs_again_while_another_area_of_the_project_is_still_at_work()
    {
        await TwoAreas();
        var runner = new HeldAreaRunner(_projects, _drakes);

        await runner.CycleAsync().WaitAsync(Wait);
        await Until(() => runner.StartedCount("p:web") == 1 && runner.StartedCount("p:api") == 1);

        // The next cycles take the web area up again while the api area's run goes on
        for (var i = 0; i < 20 && runner.StartedCount("p:web") < 2; i++)
        {
            await runner.CycleAsync().WaitAsync(Wait);
            await Task.Delay(50);
        }

        runner.StartedCount("p:web").Should().BeGreaterThan(1, "a ready task in one area no longer waits for another area's run");
        runner.StartedCount("p:api").Should().Be(1, "an area still at work is not started again beside its own run");

        runner.ReleaseApi.SetResult();
        await runner.WhenIdleAsync().WaitAsync(Wait);
    }

    [Fact]
    public async Task A_Drake_still_at_work_is_not_removed_though_its_tasks_read_done_and_the_project_waits_for_it()
    {
        var project = await TwoAreas();
        var runner = new HeldAreaRunner(_projects, _drakes);
        await runner.CycleAsync().WaitAsync(Wait);
        await Until(() => runner.StartedCount("p:api") == 1);

        // Every task of both areas reads Done, in the Drakes and in the files, while the api area's work goes on
        foreach (var area in new[] { "api", "web" })
        {
            foreach (var task in _drakes.GetDrake($"p:{area}")!.GetAllTasks())
                task.Status = TaskStatus.Done;
            var tracker = new TaskTracker();
            tracker.LoadFromFile(project.Paths.TaskFiles[area]);
            foreach (var task in tracker.GetAllTasks())
                tracker.UpdateTask(task, TaskStatus.Done);
            tracker.SaveToFile(project.Paths.TaskFiles[area]);
        }

        for (var i = 0; i < 3; i++)
        {
            await runner.CycleAsync().WaitAsync(Wait);
            await Task.Delay(50);
        }

        _drakes.GetDrake("p:api").Should().NotBeNull("a Drake is never removed under its own runs");
        _projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.InProgress,
            "the project is not finished while one of its areas is still at work");

        runner.ReleaseApi.SetResult();
        await runner.WhenIdleAsync().WaitAsync(Wait);
        await runner.CycleAsync().WaitAsync(Wait);
        await Until(() => _projects.GetProject(project.Id)!.Status == ProjectStatus.AwaitingVerification);
    }

    [Fact]
    public async Task Waiting_for_the_work_includes_area_work_started_after_the_wait_began()
    {
        await TwoAreas();
        var runner = new HeldAreaRunner(_projects, _drakes);

        runner.ProjectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await runner.CycleAsync().WaitAsync(Wait);
        var idle = runner.WhenIdleAsync(); // begun before the project's work started its areas
        runner.ProjectGate.SetResult();
        await Until(() => runner.StartedCount("p:api") == 1);
        await Task.Delay(100);

        idle.IsCompleted.Should().BeFalse("the api area's work, started by its project's, is still going");
        runner.ReleaseApi.SetResult();
        await idle.WaitAsync(Wait);
    }

    [Fact]
    public async Task Shutdown_waits_for_an_areas_work_started_by_its_project()
    {
        await TwoAreas();
        var runner = new HeldAreaRunner(_projects, _drakes);
        await runner.CycleAsync().WaitAsync(Wait);
        await Until(() => runner.StartedCount("p:api") == 1);

        var stop = runner.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        stop.IsCompleted.Should().BeFalse("the area's run saves and ends before the host flushes (TASK-121)");

        runner.ReleaseApi.SetResult();
        await stop.WaitAsync(Wait);
    }
}
