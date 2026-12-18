using System.Collections.Concurrent;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-290 (CR-17): one execution cycle awaited every Kobold run of every project, and a cycle never overlaps the next,
/// so a task ready in one project waited for the slowest run in another, however long. Each project's work now goes on
/// past its cycle; a project still working from an earlier cycle is left alone, so nothing within a project overlaps
/// itself, and shutdown still waits for every project's runs to save and end (TASK-121).
/// </summary>
public class ExecutionCycleTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private DrakeFactory _drakes = null!;

    /// <summary>A project's work as the cycle starts it: the slow project's is held open until released.</summary>
    private sealed class HeldRunner(ProjectService projects, DrakeFactory drakes, string slowProjectId)
        : DrakeExecutionService(NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public readonly TaskCompletionSource ReleaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> Started = new();

        public Task RunCycleAsync() => ExecuteCycleAsync(CancellationToken.None);

        protected override async Task ProcessProjectAsync(Project project, CancellationToken cancellationToken)
        {
            Started.Enqueue(project.Id);
            if (project.Id == slowProjectId)
                await ReleaseSlow.Task;
        }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_cycle_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _dir, DefaultProvider = "ollama" };
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: _repo);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config),
            NullLogger<ProjectService>.Instance, new GitService(), config);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Project> InProgressProject(string name)
    {
        var project = new Project
        {
            Name = name,
            OwnerId = Guid.NewGuid().ToString(),
            Status = ProjectStatus.InProgress,
            ExecutionState = ProjectExecutionState.Running,
        };
        await _repo.AddAsync(project);
        await _repo.SetAgentEnabledAsync(project.Id, "drake", true);
        return project;
    }

    [Fact]
    public async Task A_project_whose_run_is_still_going_does_not_hold_up_another_projects_next_cycle()
    {
        var slow = await InProgressProject("slow");
        var runner = new HeldRunner(_projects, _drakes, slow.Id);

        var firstCycle = runner.RunCycleAsync();
        await firstCycle.WaitAsync(TimeSpan.FromSeconds(5)); // the cycle ends while the slow project's run goes on
        var other = await InProgressProject("other");
        await runner.RunCycleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        runner.Started.Should().Equal([slow.Id, other.Id],
            "the other project starts while the slow one works, and the slow one is not started again beside itself");

        runner.ReleaseSlow.SetResult();
        await runner.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await runner.RunCycleAsync();
        await runner.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        runner.Started.Count(id => id == slow.Id).Should().Be(2, "once its work ended, the next cycle takes it up again");
    }

    [Fact]
    public async Task Shutdown_waits_for_the_project_work_still_going()
    {
        var slow = await InProgressProject("slow");
        var runner = new HeldRunner(_projects, _drakes, slow.Id);
        await runner.RunCycleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var stop = runner.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        stop.IsCompleted.Should().BeFalse("a run still going saves its plan and ends before the host flushes (TASK-121)");

        runner.ReleaseSlow.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
