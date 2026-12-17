using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-289 (CR-15, CR-16): the Kobold factory is the server's, shared by every Drake of every project. A Drake's
/// stuck sweep asked it for every Working Kobold past the Drake's own project's timeout and failed them all, so a project
/// with a short timeout failed the healthy runs of a project with a long one (CR-15). It marked a stuck Kobold Failed
/// without cancelling its run, so a call that truly hung went on (CR-16). A Drake now sweeps, counts and unsummons only
/// the Kobolds of its own tasks, and cancels a stuck run before failing it.
/// </summary>
public class StuckSweepTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _projects = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_stuck_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _projects.InitializeAsync();
        _kobolds = new KoboldFactory(_projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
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

    private async Task<Project> ProjectWithTimeout(string name, int koboldTimeoutSeconds)
    {
        var project = new Project
        {
            Name = name,
            Agents = new AgentsConfig { Kobold = new AgentConfig { Enabled = true, Timeout = koboldTimeoutSeconds } }
        };
        await _projects.AddAsync(project);
        return project;
    }

    private (Drake Drake, TaskRecord Task) DrakeWithWorkingTask(Project project, string area)
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask($"[{area}-1] Build the {area}");
        tracker.UpdateTask(task, TaskStatus.Working, "coding");
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, $"{project.Name}-{area}-tasks.md"), "ollama",
            projectId: project.Id, projectRepository: _projects);
        return (drake, task);
    }

    /// <summary>A Kobold on the task, Working, with its last model response <paramref name="idle"/> ago.</summary>
    private Kobold WorkingKobold(Project project, TaskRecord task, TimeSpan idle)
    {
        var kobold = _kobolds.CreateKobold("ollama", "coding", projectId: project.Id);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, project.Id);
        var since = DateTime.UtcNow - idle;
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Working);
        typeof(Kobold).GetProperty(nameof(Kobold.StartedAt))!.SetValue(kobold, since);
        typeof(Kobold).GetProperty(nameof(Kobold.LastLlmResponseAt))!.SetValue(kobold, since);
        return kobold;
    }

    [Fact]
    public async Task A_short_timeout_projects_sweep_leaves_a_long_timeout_projects_kobold_working()
    {
        var quick = await ProjectWithTimeout("quick", koboldTimeoutSeconds: 60);
        var patient = await ProjectWithTimeout("patient", koboldTimeoutSeconds: 3600);
        var (quickDrake, quickTask) = DrakeWithWorkingTask(quick, "api");
        var (patientDrake, patientTask) = DrakeWithWorkingTask(patient, "api");
        var quickKobold = WorkingKobold(quick, quickTask, TimeSpan.FromMinutes(10));
        var patientKobold = WorkingKobold(patient, patientTask, TimeSpan.FromMinutes(10));

        var swept = await quickDrake.HandleStuckKoboldsAsync(TimeSpan.FromHours(2));

        swept.Should().ContainSingle().Which.KoboldId.Should().Be(quickKobold.Id, "past its own project's minute");
        quickKobold.Status.Should().Be(KoboldStatus.Failed);
        patientKobold.Status.Should().Be(KoboldStatus.Working,
            "ten minutes idle is within its own project's hour, and another project's Drake does not judge it");
        patientTask.Status.Should().Be(TaskStatus.Working);
        (await patientDrake.HandleStuckKoboldsAsync(TimeSpan.FromHours(2))).Should().BeEmpty();
    }

    [Fact]
    public async Task Another_areas_drake_of_the_same_project_does_not_sweep_its_kobold()
    {
        var project = await ProjectWithTimeout("shop", koboldTimeoutSeconds: 60);
        var (apiDrake, _) = DrakeWithWorkingTask(project, "api");
        var (_, webTask) = DrakeWithWorkingTask(project, "web");
        var webKobold = WorkingKobold(project, webTask, TimeSpan.FromMinutes(10));

        (await apiDrake.HandleStuckKoboldsAsync(TimeSpan.FromHours(2))).Should().BeEmpty();

        webKobold.Status.Should().Be(KoboldStatus.Working, "its task is the web area Drake's, which writes its state");
    }

    [Fact]
    public async Task A_stuck_kobolds_run_is_cancelled_when_it_is_failed()
    {
        var project = await ProjectWithTimeout("shop", koboldTimeoutSeconds: 60);
        var (drake, task) = DrakeWithWorkingTask(project, "api");
        var kobold = WorkingKobold(project, task, TimeSpan.FromMinutes(10));
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);

        await drake.HandleStuckKoboldsAsync(TimeSpan.FromHours(2));

        run.IsCancellationRequested.Should().BeTrue("a call that truly hangs would otherwise go on");
        kobold.Status.Should().Be(KoboldStatus.Failed);
        task.Status.Should().Be(TaskStatus.Failed);
    }

    [Fact]
    public async Task A_drake_counts_and_unsummons_only_its_own_kobolds()
    {
        var quick = await ProjectWithTimeout("quick", koboldTimeoutSeconds: 60);
        var patient = await ProjectWithTimeout("patient", koboldTimeoutSeconds: 3600);
        var (quickDrake, quickTask) = DrakeWithWorkingTask(quick, "api");
        var (_, patientTask) = DrakeWithWorkingTask(patient, "api");
        WorkingKobold(quick, quickTask, TimeSpan.Zero);
        var patientKobold = WorkingKobold(patient, patientTask, TimeSpan.Zero);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(patientKobold, KoboldStatus.Done);

        var stats = quickDrake.GetStatistics();
        (stats.TotalKobolds, stats.WorkingKobolds, stats.DoneKobolds).Should().Be((1, 1, 0));

        quickDrake.UnsummonCompletedKobolds().Should().Be(0, "the finished Kobold is the other project's");
        _kobolds.GetKobold(patientKobold.Id).Should().NotBeNull();
    }
}
