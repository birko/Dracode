using System.Text.Json;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-398: Dragon's task tools see every area of a project, the ones with no live Drake included, take a task by what
/// their lists show of it, and leave the task store agreeing with the task files.
/// </summary>
public class CouncilTaskToolsTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlTaskRepository _store = null!;
    private DrakeFactory _drakes = null!;
    private readonly List<Project> _projects = [];
    private CallerProjects Projects => new(() => _projects, () => true);

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_council_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        var db = Path.Combine(_dir, "koboldlair.db");
        var projects = new SqlProjectRepository(db);
        await projects.InitializeAsync();
        _store = new SqlTaskRepository(db);
        await _store.InitializeAsync();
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
        _drakes = new DrakeFactory(new KoboldFactory(projects, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, taskRepository: _store, projectRepository: projects);
    }

    public Task DisposeAsync()
    {
        foreach (var project in _projects)
            _drakes.RemoveAllDrakesForProject(project.Id);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private Project NewProject(string name)
    {
        var project = new Project { Id = $"id-{name}", Name = name, OwnerId = "o", Status = ProjectStatus.InProgress };
        _projects.Add(project);
        return project;
    }

    /// <summary>An area's task file with one task per status, their store rows, and a live Drake when asked.</summary>
    private async Task<List<string>> AddArea(Project project, string area, bool live, params TaskStatus[] statuses)
    {
        var file = Path.Combine(_dir, project.Name, "tasks", $"{area}-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        for (var i = 0; i < statuses.Length; i++)
        {
            var task = tracker.AddTask($"[{area}-{i + 1}] {area} work {i + 1}");
            tracker.UpdateTask(task, statuses[i], "coding");
            if (statuses[i] == TaskStatus.Failed)
                tracker.SetError(task, $"{area} broke");
        }
        tracker.SaveToFile(file);
        foreach (var task in tracker.GetAllTasks())
            await _store.AddTaskAsync(project.Id, area, new TaskRecord
            {
                Id = task.Id, Task = task.Task, ProjectId = project.Id, Status = task.Status, ErrorMessage = task.ErrorMessage
            });
        project.Paths.TaskFiles[area] = file;
        if (live)
            _drakes.CreateDrake(file, $"{project.Name}:{area}", projectId: project.Id);
        return tracker.GetAllTasks().Select(t => t.Id).ToList();
    }

    private static TaskRecord FromFile(Project project, string area, string id)
    {
        var tracker = new TaskTracker();
        tracker.LoadFromFile(project.Paths.TaskFiles[area]);
        return tracker.GetTaskById(id)!;
    }

    /// <summary>The arguments as a model's call brings them: JSON values.</summary>
    private static Dictionary<string, object> Json(object arguments) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments))!;

    private async Task<(Project Project, List<string> Backend)> HalfDone()
    {
        var project = NewProject("shop");
        var backend = await AddArea(project, "backend", live: false, TaskStatus.Done, TaskStatus.Done);
        await AddArea(project, "frontend", live: true, TaskStatus.Unassigned, TaskStatus.Unassigned);
        return (project, backend);
    }

    // --- SH-35: every area ---

    [Fact]
    public async Task Progress_counts_an_area_with_no_live_Drake()
    {
        await HalfDone();
        var tool = new ProjectProgressTool(_drakes, Projects, _dir);

        (await tool.ExecuteAsync("", Json(new { action = "overview", project = "shop" })))
            .Should().Contain("(2/4 tasks)").And.Contain("| backend | 2 | 2 | 100% |").And.Contain("| frontend | 2 | 0 | 0% |");
        (await tool.ExecuteAsync("", Json(new { action = "all" }))).Should().Contain("4 tasks, 2 done");
    }

    [Fact]
    public async Task Task_details_list_and_find_a_task_of_an_area_with_no_live_Drake()
    {
        var (_, backend) = await HalfDone();
        var tool = new ViewTaskDetailsTool(_drakes, Projects, _dir);

        (await tool.ExecuteAsync("", Json(new { action = "list", project = "shop" }))).Should().Contain("(2/4 tasks completed)");
        (await tool.ExecuteAsync("", Json(new { action = "detail", project = "shop", task_id = backend[0][..8] })))
            .Should().Contain("backend work 1");
    }

    [Fact]
    public async Task A_live_Drakes_tasks_are_shown_as_it_holds_them_not_as_its_file_has_them()
    {
        var project = NewProject("shop");
        await AddArea(project, "api", live: true, TaskStatus.Unassigned);
        var drake = _drakes.GetDrakesByProject(project.Id).Single();
        drake.GetAllTasks().Single().Status = TaskStatus.Done;

        (await new ProjectProgressTool(_drakes, Projects, _dir).ExecuteAsync("", Json(new { action = "overview", project = "shop" })))
            .Should().Contain("(1/1 tasks)").And.Contain("| api | 1 | 1 | 100% |");
    }

    [Fact]
    public async Task An_unreadable_area_is_named_and_hides_no_other()
    {
        var (project, _) = await HalfDone();
        await File.WriteAllTextAsync(Path.ChangeExtension(project.Paths.TaskFiles["backend"], ".json"), "{ broken");

        foreach (var reply in new[]
        {
            await new ProjectProgressTool(_drakes, Projects, _dir).ExecuteAsync("", Json(new { action = "overview", project = "shop" })),
            await new ProjectProgressTool(_drakes, Projects, _dir).ExecuteAsync("", Json(new { action = "all" })),
            await new ViewTaskDetailsTool(_drakes, Projects, _dir).ExecuteAsync("", Json(new { action = "list", project = "shop" })),
            await new RetryFailedTaskTool(_drakes, Projects).ExecuteAsync("", Json(new { action = "list" })),
            await new BatchTaskTool(_drakes, Projects).ExecuteAsync("", Json(new { action = "list_blocked" })),
        })
            reply.Should().Contain("could not be read: backend");
        (await new ProjectProgressTool(_drakes, Projects, _dir).ExecuteAsync("", Json(new { action = "overview", project = "shop" })))
            .Should().Contain("(0/2 tasks)");
    }

    [Fact]
    public async Task A_fully_blocked_area_is_listed_and_reset_beside_a_live_one()
    {
        var project = NewProject("shop");
        var ui = await AddArea(project, "ui", live: false, TaskStatus.BlockedByFailure);
        await AddArea(project, "api", live: true, TaskStatus.Unassigned);
        var tool = new BatchTaskTool(_drakes, Projects);

        (await tool.ExecuteAsync("", Json(new { action = "list_blocked" }))).Should().Contain("ui work 1");
        (await tool.ExecuteAsync("", Json(new { action = "reset_blocked", project = "shop" }))).Should().Contain("Reset 1 blocked");

        FromFile(project, "ui", ui[0]).Status.Should().Be(TaskStatus.Unassigned);
        (await _store.GetByIdAsync(ui[0]))!.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_task_of_an_area_with_no_live_Drake_is_reassigned()
    {
        var project = NewProject("shop");
        var ui = await AddArea(project, "ui", live: false, TaskStatus.Failed);
        await AddArea(project, "api", live: true, TaskStatus.Unassigned);

        (await new BatchTaskTool(_drakes, Projects).ExecuteAsync("",
            Json(new { action = "reassign", task_id = ui[0][..8], agent_type = "react" }))).Should().Contain("to react");

        FromFile(project, "ui", ui[0]).AssignedAgent.Should().Be("react");
    }

    // --- SH-34 ---

    [Theory]
    [InlineData("""{"show_areas":true}""", true)]
    [InlineData("""{"show_areas":"True"}""", true)]
    [InlineData("""{"show_areas":false}""", false)]
    [InlineData("{}", false)]
    public async Task The_areas_are_shown_when_asked_for(string flag, bool shown)
    {
        await HalfDone();
        var input = JsonSerializer.Deserialize<Dictionary<string, object>>(flag)!;
        (input["action"], input["project"]) = ("list", "shop");

        var reply = await new ViewTaskDetailsTool(_drakes, Projects, _dir).ExecuteAsync("", input);

        if (shown) reply.Should().Contain("By Area").And.Contain("backend: 2/2 (100%)").And.Contain("frontend: 0/2 (0%)");
        else reply.Should().NotContain("By Area");
    }

    // --- SH-173: what the list shows names a task ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_task_is_retried_by_the_id_the_list_shows(bool live)
    {
        var project = NewProject("shop");
        var api = await AddArea(project, "api", live, TaskStatus.Failed);
        await AddArea(project, "ui", live: true, TaskStatus.Unassigned);
        var tool = new RetryFailedTaskTool(_drakes, Projects);

        (await tool.ExecuteAsync("", Json(new { action = "list" }))).Should().Contain($"`{api[0][..8]}`").And.Contain("api broke");
        (await tool.ExecuteAsync("", Json(new { action = "retry", task_id = api[0][..8] }))).Should().Contain("has been reset");

        FromFile(project, "api", api[0]).Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_priority_is_set_by_short_id_or_tag_and_a_full_id_still_works()
    {
        var project = NewProject("shop");
        var api = await AddArea(project, "api", live: false, TaskStatus.Unassigned);
        var tool = new SetTaskPriorityTool(_drakes, Projects);

        foreach (var (reference, priority) in new[] { (api[0][..8], TaskPriority.High), ("api-1", TaskPriority.Low), (api[0], TaskPriority.Critical) })
        {
            (await tool.ExecuteAsync("", Json(new { task_id = reference, priority = priority.ToString() }))).Should().Contain("updated successfully");
            FromFile(project, "api", api[0]).Priority.Should().Be(priority);
        }
        (await tool.ExecuteAsync("", Json(new { task_id = api[0][..4], priority = "low" }))).Should().Contain("not found");
    }

    [Fact]
    public async Task A_tag_two_projects_use_changes_nothing_and_names_both()
    {
        var (first, second) = (NewProject("one"), NewProject("two"));
        var ids = new[] { (await AddArea(first, "api", false, TaskStatus.Failed))[0], (await AddArea(second, "api", false, TaskStatus.Failed))[0] };

        (await new RetryFailedTaskTool(_drakes, Projects).ExecuteAsync("", Json(new { action = "retry", task_id = "api-1" })))
            .Should().Contain("matches 2 tasks").And.Contain(ids[0]).And.Contain(ids[1]);
        (await new SetTaskPriorityTool(_drakes, Projects).ExecuteAsync("", Json(new { task_id = "api-1", priority = "low" })))
            .Should().Contain("matches 2 tasks");

        FromFile(first, "api", ids[0]).Status.Should().Be(TaskStatus.Failed);
    }

    // --- SH-175 ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_all_takes_every_area_and_the_store_follows(bool oneLive)
    {
        var project = NewProject("shop");
        var api = await AddArea(project, "api", live: false, TaskStatus.Failed, TaskStatus.Done);
        var ui = await AddArea(project, "ui", live: oneLive, TaskStatus.Failed);

        (await new RetryFailedTaskTool(_drakes, Projects).ExecuteAsync("", Json(new { action = "retry_all", project_id = "shop" })))
            .Should().Contain("Reset 2 failed");

        FromFile(project, "api", api[0]).Status.Should().Be(TaskStatus.Unassigned);
        FromFile(project, "api", api[1]).Status.Should().Be(TaskStatus.Done);
        FromFile(project, "ui", ui[0]).Status.Should().Be(TaskStatus.Unassigned);
        var row = (await _store.GetByIdAsync(api[0]))!;
        row.Status.Should().Be(TaskStatus.Unassigned);
        row.ErrorMessage.Should().BeNullOrEmpty();
    }
}
