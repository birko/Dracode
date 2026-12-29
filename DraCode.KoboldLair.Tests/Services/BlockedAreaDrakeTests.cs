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
/// TASK-287 (CR-11): an area whose unassigned tasks all wait on a failed or parked task keeps its Drake. The Drake cycle
/// used to create it (creation asks <see cref="DrakeExecutionService.HasTasksNeedingADrake"/>) and then remove it in the
/// same cycle because no unassigned task was ready, so failure recovery and the decision-expiry sweep, which work only
/// through live Drakes, never saw the area: its failed task was never retried and a decision never timed out.
/// </summary>
public class BlockedAreaDrakeTests : IAsyncLifetime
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
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_blockedarea_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);

        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();

        // A provider must exist to build a Drake; nothing here sends a request to it
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" },
                    Configuration = new()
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

    /// <summary>api-1 as given, api-2 blocked by its failure, api-3 waiting on api-2: no unassigned task is ready.</summary>
    private async Task<(Project Project, string TaskFile)> ProjectWithApi1(Action<TaskTracker, TaskRecord> shapeApi1)
    {
        var specPath = Path.Combine(_dir, "p", "specification.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# p");

        var taskFile = Path.Combine(_dir, "p", "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(taskFile)!);
        var tracker = new TaskTracker();
        var api1 = tracker.AddTask("[api-1] build the users endpoint");
        var api2 = tracker.AddTask("[api-2] build the orders endpoint (depends on: api-1)");
        tracker.AddTask("[api-3] build the reports endpoint (depends on: api-2)");
        shapeApi1(tracker, api1);
        tracker.UpdateTask(api2, TaskStatus.BlockedByFailure);
        tracker.SaveToFile(taskFile);

        var project = new Project
        {
            Name = "p",
            OwnerId = Guid.NewGuid().ToString(),
            Status = ProjectStatus.InProgress,
            ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = specPath, TaskFiles = { ["api"] = taskFile } }
        };
        await _repo.AddAsync(project);
        await _repo.SetAgentEnabledAsync(project.Id, "drake", true);
        return (project, taskFile);
    }

    private static TaskRecord Read(string taskFile, string tag)
    {
        var tracker = new TaskTracker();
        tracker.LoadFromFile(taskFile);
        return tracker.GetAllTasks().Single(t => TaskTags.Of(t.Task) == tag);
    }

    [Fact]
    public async Task A_failed_task_in_an_area_whose_other_tasks_wait_on_it_is_retried_after_its_backoff()
    {
        var (project, taskFile) = await ProjectWithApi1((tracker, api1) =>
        {
            tracker.UpdateTask(api1, TaskStatus.Failed);
            tracker.SetError(api1, "connection reset by peer", category: ErrorClassifier.ErrorCategory.Transient);
            api1.NextRetryAt = DateTime.UtcNow.AddSeconds(-1); // the backoff has passed
        });

        await _cycle.RunAsync();
        _drakes.GetDrakesByProject(project.Id).Should().ContainSingle("the area has a failed task to retry");

        var job = new FailureRecoveryJob(NullLogger<FailureRecoveryJob>.Instance, _repo, _projects,
            new ProviderCircuitBreaker(), _drakes);
        await job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));

        var api1 = Read(taskFile, "api-1");
        api1.Status.Should().Be(TaskStatus.Unassigned);
        api1.RetryCount.Should().Be(1);
        api1.ErrorMessage.Should().Be("Retry 1/5 - Previous error: connection reset by peer", "the previous error is kept (TASK-352)");
    }

    [Fact]
    public async Task Each_retry_that_fails_too_makes_the_next_one_wait_longer()
    {
        // TASK-352: the wait was cleared as the retry started, so a failing task was retried on every cycle
        var (project, taskFile) = await ProjectWithApi1((tracker, api1) =>
        {
            tracker.UpdateTask(api1, TaskStatus.Failed);
            tracker.SetError(api1, "connection reset by peer");
        });
        await _cycle.RunAsync();
        var drake = _drakes.GetDrakesByProject(project.Id).Single();
        var task = drake.GetAllTasks().Single(t => TaskTags.Of(t.Task) == "api-1");
        var job = new FailureRecoveryJob(NullLogger<FailureRecoveryJob>.Instance, _repo, _projects,
            new ProviderCircuitBreaker(), _drakes);
        Task Recover() => job.ExecuteAsync(new JobContext(Guid.NewGuid(), 1, DateTime.UtcNow));

        foreach (var (retry, minutes) in new[] { (1, 2), (2, 5), (3, 15), (4, 30), (5, 30) })
        {
            await Recover();
            task.Status.Should().Be(TaskStatus.Failed, "retry {0} has to wait", retry);
            task.NextRetryAt = DateTime.UtcNow.AddSeconds(-1); // the wait passes
            await Recover();
            task.Status.Should().Be(TaskStatus.Unassigned);
            task.RetryCount.Should().Be(retry);

            var failedAt = DateTime.UtcNow;
            await drake.UpdateTaskWithWalAsync(task, TaskStatus.Failed, "coding", $"network failure {retry}");
            task.NextRetryAt.Should().BeCloseTo(failedAt.AddMinutes(minutes), TimeSpan.FromSeconds(20));
        }

        task.NextRetryAt = DateTime.UtcNow.AddSeconds(-1);
        await Recover();
        task.RetryCount.Should().Be(5, "its retries are used up");
        await drake.SaveTasksToFileAsync();
        Read(taskFile, "api-1").ErrorMessage.Should().Be("network failure 5");
    }

    [Fact]
    public async Task An_area_whose_tasks_wait_on_a_parked_task_keeps_the_Drake_that_expires_its_decision()
    {
        var (project, _) = await ProjectWithApi1((tracker, api1) => tracker.UpdateTask(api1, TaskStatus.AwaitingHumanDecision));

        await _cycle.RunAsync();
        await _cycle.RunAsync();

        // DrakeMonitoringService expires overdue decisions only through GetDrakesByProject
        _drakes.GetDrakesByProject(project.Id).Should().ContainSingle();
    }

    [Fact]
    public async Task An_area_blocked_by_another_areas_failure_goes_on_once_that_task_is_done()
    {
        // TASK-373 (SH-1): api-2 stays blocked with api-3 waiting on it, and the area got no Drake to unblock them
        var (project, taskFile) = await ProjectWithApi1((tracker, api1) => tracker.UpdateTask(api1, TaskStatus.Done));
        var db = new TaskTracker();
        var db1 = db.AddTask("[db-1] create the tables");
        db.UpdateTask(db1, TaskStatus.Failed);
        db.SaveToFile(Path.Combine(Path.GetDirectoryName(taskFile)!, "db-tasks.md"));
        var api = new TaskTracker();
        api.LoadFromFile(taskFile);
        var api2 = api.GetAllTasks().Single(t => TaskTags.Of(t.Task) == "api-2");
        (api2.Task, api2.Dependencies) = ("[api-2] build the orders endpoint (depends on: db-1)", ["db-1"]);
        api.SaveToFile(taskFile);

        await _cycle.RunAsync();
        var drake = _drakes.GetDrakesByProject(project.Id).Should().ContainSingle("something has to unblock api-2").Subject;
        drake.GetAllTasks().Single(t => TaskTags.Of(t.Task) == "api-2").Status.Should().Be(TaskStatus.BlockedByFailure);

        db.UpdateTask(db1, TaskStatus.Done);
        db.SaveToFile(Path.Combine(Path.GetDirectoryName(taskFile)!, "db-tasks.md"));

        drake.GetUnassignedTasks().Select(t => TaskTags.Of(t.Task.Task)).Should().Equal("api-2");
    }

    [Theory]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Cancelled)] // SH-9: only an area of done tasks gave up its Drake
    public async Task A_finished_area_gives_up_its_Drake_and_the_project_goes_to_verification(TaskStatus last)
    {
        // TASK-373: the check came right after the cycle had started the area's work, so the area always read as at work
        // and the project finished only after a restart
        var (project, _) = await ProjectWithApi1((tracker, api1) => tracker.UpdateTask(api1, TaskStatus.AwaitingHumanDecision));
        await _cycle.RunAsync();
        var drake = _drakes.GetDrakesByProject(project.Id).Should().ContainSingle().Subject;
        foreach (var task in drake.GetAllTasks())
            drake.UpdateTask(task, TaskTags.Of(task.Task) == "api-3" ? last : TaskStatus.Done);
        await drake.SaveTasksToFileAsync();

        await _cycle.RunAsync();

        _drakes.GetDrakesByProject(project.Id).Should().BeEmpty();
        _projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.AwaitingVerification);
    }

    [Fact]
    public void An_area_whose_tasks_only_wait_on_another_areas_task_may_still_unload_its_Drake()
    {
        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] build the users endpoint (depends on: db-1)");
        tracker.AddTask("[api-2] build the orders endpoint (depends on: api-1)");

        DrakeExecutionService.MayUnloadIdleDrake(tracker.GetAllTasks()).Should().BeTrue();
    }

    [Fact]
    public void An_area_waiting_on_another_area_is_blocked_until_that_task_is_done_read_past_an_unreadable_area()
    {
        // The service reads the other areas through the Drake's own load (TASK-340); its copy stopped at the first
        // unreadable file and missed the done tasks of the areas after it
        var tasks = Path.Combine(_dir, "q", "tasks");
        Directory.CreateDirectory(tasks);
        var own = Path.Combine(tasks, "web-tasks.md");
        var web = new TaskTracker();
        web.AddTask("[web-1] show the users (depends on: zapi-1)");
        web.SaveToFile(own);
        File.WriteAllText(Path.Combine(tasks, "aaa-tasks.md"), "# broken");
        File.WriteAllText(Path.Combine(tasks, "aaa-tasks.json"), "{ not json");
        var api = new TaskTracker();
        var api1 = api.AddTask("[zapi-1] serve the users");
        api.UpdateTask(api1, TaskStatus.Failed);
        api.SaveToFile(Path.Combine(tasks, "zapi-tasks.md"));

        _cycle.IsAreaFullyBlocked(own).Should().BeTrue("its dependency failed in the other area");

        api.UpdateTask(api1, TaskStatus.Done);
        api.SaveToFile(Path.Combine(tasks, "zapi-tasks.md"));
        _cycle.IsAreaFullyBlocked(own).Should().BeFalse("its dependency is done in the other area");
    }

    [Theory]
    [InlineData(TaskStatus.Failed)]
    [InlineData(TaskStatus.BlockedByFailure)]
    [InlineData(TaskStatus.AwaitingHumanDecision)]
    [InlineData(TaskStatus.Verify)]
    [InlineData(TaskStatus.Working)]
    [InlineData(TaskStatus.NotInitialized)]
    public void A_Drake_is_not_unloaded_while_a_task_needs_it(TaskStatus status)
    {
        var tracker = new TaskTracker();
        var first = tracker.AddTask("[a-1] first");
        tracker.AddTask("[a-2] second (depends on: a-1)");
        tracker.UpdateTask(first, status);

        DrakeExecutionService.MayUnloadIdleDrake(tracker.GetAllTasks()).Should().BeFalse();
    }
}
