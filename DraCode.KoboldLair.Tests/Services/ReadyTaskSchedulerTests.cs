using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// <see cref="ReadyTaskScheduler"/> on its own (TASK-340, CR-42): which of a Drake's tasks are ready, dependencies met
/// across the project's areas, a task blocked by a failed dependency and unblocked again, the order ready tasks start in,
/// and the cross-area loads <c>DrakeExecutionService</c> reads through the same copy.
/// </summary>
public class ReadyTaskSchedulerTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _tasks = null!;
    private KoboldFactory _kobolds = null!;
    private SqlProjectRepository _projects = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_sched_{Guid.NewGuid():N}");
        _tasks = Path.Combine(_dir, "tasks");
        Directory.CreateDirectory(_tasks);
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

    private string OwnFile => Path.Combine(_tasks, "backend-tasks.md");

    private (ReadyTaskScheduler scheduler, TaskTracker tracker) NewScheduler()
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, OwnFile, "ollama", projectId: "proj-sched");
        return (drake._scheduler, tracker);
    }

    /// <summary>Writes another area's task file holding <paramref name="tasks"/> in their statuses.</summary>
    private void Area(string name, params (string Text, TaskStatus Status)[] tasks)
    {
        var tracker = new TaskTracker();
        foreach (var (text, status) in tasks)
            tracker.UpdateTask(tracker.AddTask(text), status, "python");
        tracker.SaveToFile(Path.Combine(_tasks, $"{name}-tasks.md"));
    }

    private void UnreadableArea(string name)
    {
        File.WriteAllText(Path.Combine(_tasks, $"{name}-tasks.md"), "# broken");
        File.WriteAllText(Path.Combine(_tasks, $"{name}-tasks.json"), "{ not json");
    }

    [Fact]
    public void A_dependency_done_in_another_area_is_met_and_one_open_there_keeps_the_task_waiting()
    {
        Area("frontend", ("[ui-1] Build the page", TaskStatus.Done), ("[ui-2] Style the page", TaskStatus.Working));
        var (scheduler, tracker) = NewScheduler();
        var met = tracker.AddTask("[api-1] Serve the page (depends on: ui-1)");
        var waiting = tracker.AddTask("[api-2] Serve the styles (depends on: ui-2)");

        var ready = scheduler.GetUnassignedTasks().Select(r => r.Task.Id).ToList();

        ready.Should().Equal(met.Id);
        waiting.Status.Should().Be(TaskStatus.Unassigned, "an open dependency is waited on, not a failure");
    }

    [Fact]
    public void A_dependency_failed_in_another_area_blocks_the_task_and_its_success_there_unblocks_it()
    {
        Area("frontend", ("[ui-1] Build the page", TaskStatus.Failed));
        var (scheduler, tracker) = NewScheduler();
        var task = tracker.AddTask("[api-1] Serve the page (depends on: ui-1)");

        scheduler.GetUnassignedTasks().Should().BeEmpty();
        task.Status.Should().Be(TaskStatus.BlockedByFailure);

        Area("frontend", ("[ui-1] Build the page", TaskStatus.Done));
        scheduler.GetUnassignedTasks().Select(r => r.Task.Id).Should().Equal(task.Id);
        task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public void The_structured_dependencies_are_read_before_the_ones_written_in_the_text()
    {
        var (scheduler, tracker) = NewScheduler();
        var task = tracker.AddTask("[api-1] Serve the page (depends on: never-1)");
        task.Dependencies = new List<string> { "db-1" };
        var db = tracker.AddTask("[db-1] Create the schema");

        scheduler.GetUnassignedTasks().Select(r => r.Task.Id).Should().Equal(db.Id);

        tracker.UpdateTask(db, TaskStatus.Done, "python");
        scheduler.GetUnassignedTasks().Select(r => r.Task.Id).Should().Equal(new[] { task.Id }, "never-1 is only in the text");
    }

    [Fact]
    public void Ready_tasks_start_by_priority_then_the_simplest_first()
    {
        var (scheduler, tracker) = NewScheduler();
        var integrate = tracker.AddTask("[a-1] Integrate the payment gateway");
        var implement = tracker.AddTask("[a-2] Implement the cart");
        var setup = tracker.AddTask("[a-3] Setup the solution");
        var urgent = tracker.AddTask("[a-4] Integrate the login", TaskPriority.Critical);
        var low = tracker.AddTask("[a-5] Setup the docs", TaskPriority.Low);

        scheduler.GetUnassignedTasks().Select(r => r.Task.Id).Should()
            .Equal(urgent.Id, setup.Id, implement.Id, integrate.Id, low.Id);
    }

    [Fact]
    public void A_ready_task_runs_as_its_agent_type_or_coding_when_it_names_none()
    {
        var (scheduler, tracker) = NewScheduler();
        var python = tracker.AddTask("[a-1] Write the script");
        tracker.UpdateTask(python, TaskStatus.Unassigned, "python");
        var none = tracker.AddTask("[a-2] Write the other script");

        var ready = scheduler.GetUnassignedTasks().ToDictionary(r => r.Task.Id, r => r.AgentType);

        ready[python.Id].Should().Be("python");
        ready[none.Id].Should().Be("coding");
        scheduler.HasReadyTasks().Should().BeTrue();
    }

    [Fact]
    public void An_area_whose_tasks_all_wait_has_no_ready_task()
    {
        var (scheduler, tracker) = NewScheduler();
        tracker.AddTask("[a-1] First (depends on: elsewhere-1)");
        tracker.AddTask("[a-2] Second (depends on: a-1)");

        scheduler.HasReadyTasks().Should().BeFalse();
    }

    [Fact]
    public void The_other_areas_loads_skip_the_own_file_and_read_past_an_unreadable_one()
    {
        UnreadableArea("aaa");
        Area("zzz", ("[z-1] Done there", TaskStatus.Done), ("[z-2] Failed there", TaskStatus.Failed));
        var (scheduler, tracker) = NewScheduler();
        tracker.UpdateTask(tracker.AddTask("[own-1] Done here"), TaskStatus.Done, "python");
        tracker.SaveToFile(OwnFile);

        ReadyTaskScheduler.OtherAreaTaskTexts(OwnFile, TaskStatus.Done, null, "test")
            .Should().BeEquivalentTo(new[] { "[z-1] Done there" }, "an unreadable area before it no longer hides it (TASK-340)");
        ReadyTaskScheduler.OtherAreaTaskTexts(OwnFile, TaskStatus.Failed, null, "test")
            .Should().BeEquivalentTo(new[] { "[z-2] Failed there" });
        scheduler.LoadTasksFromOtherAreas().Select(t => t.Task).Should()
            .BeEquivalentTo(new[] { "[z-1] Done there", "[z-2] Failed there" });
    }

    [Fact]
    public void A_project_with_no_tasks_folder_has_no_other_areas()
    {
        var elsewhere = Path.Combine(_dir, "missing", "tasks", "backend-tasks.md");

        ReadyTaskScheduler.OtherAreaTaskTexts(elsewhere, TaskStatus.Done, null, "test").Should().BeEmpty();
        ReadyTaskScheduler.TasksOfOtherAreas(Path.GetDirectoryName(elsewhere), elsewhere, null, "test").Should().BeEmpty();
    }

    [Theory]
    [InlineData("[a-1] Build it", new string[0])]
    [InlineData("[a-2] Build it (depends on: a-1)", new[] { "a-1" })]
    [InlineData("[a-3] Build it (depends on: a-1,  b-2 , )", new[] { "a-1", "b-2" })]
    [InlineData("[a-4] Build it (Depends on: a-1)", new string[0])]
    public void Dependencies_written_in_a_tasks_text_are_read_from_its_clause(string text, string[] expected)
    {
        ReadyTaskScheduler.ParseDependenciesFromDescription(text).Should().Equal(expected);
    }
}
