using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The lifecycle layer is switched on per project (TASK-211, FEATURE-078 D5): a project Dragon creates starts with it on
/// unless the person said no when asked; an imported project and one created before the switch existed start off; Dragon
/// (Warden's tool) and the web UI turn it on and off. Each Drake reads it live.
/// </summary>
public class ProjectLifecycleSwitchTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _db = null!;
    private SqlProjectRepository _projects = null!;
    private KoboldLairConfiguration _config = null!;
    private ProjectService _service = null!;
    private DrakeFactory _drakes = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_lifecycle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "koboldlair.db");
        _projects = new SqlProjectRepository(_db);
        await _projects.InitializeAsync();
        _config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(_config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(new KoboldFactory(_projects, NullLoggerFactory.Instance, _config), providers, _config,
            NullLoggerFactory.Instance, projectRepository: _projects);
        _service = new ProjectService(_projects, new WyvernFactory(providers, _projects, _config), NullLogger<ProjectService>.Instance,
            new GitService(), _config, _drakes);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private Project Register(string name, bool? lifecycle = null)
    {
        var folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(folder);
        var spec = Path.Combine(folder, "specification.md");
        File.WriteAllText(spec, $"# {name}");
        return lifecycle is { } on ? _service.RegisterProject(name, spec, "owner", lifecycleEnabled: on) : _service.RegisterProject(name, spec, "owner");
    }

    [Fact]
    public async Task A_new_project_starts_on_unless_asked_not_to_and_the_choice_survives_a_reload()
    {
        var on = Register("menu");
        var off = Register("notes", lifecycle: false);

        on.LifecycleEnabled.Should().BeTrue();
        off.LifecycleEnabled.Should().BeFalse();
        var reloaded = new SqlProjectRepository(_db);
        await reloaded.InitializeAsync();
        reloaded.GetById(on.Id)!.LifecycleEnabled.Should().BeTrue();
        reloaded.GetById(off.Id)!.LifecycleEnabled.Should().BeFalse();
    }

    [Fact]
    public void An_imported_codebase_starts_off()
    {
        var source = Path.Combine(_dir, "existing-app");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "app.py"), "print('hi')\n");

        var id = _service.RegisterExistingProject("existing-app", source, "owner");

        _projects.GetById(id!)!.LifecycleEnabled.Should().BeFalse("an imported project is changed only once adopted (D5)");
    }

    [Fact]
    public async Task A_project_created_before_the_switch_existed_is_off()
    {
        var project = Register("legacy");
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={_db};Pooling=False"))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "ALTER TABLE projects DROP COLUMN LifecycleEnabled";
            drop.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var reopened = new SqlProjectRepository(_db);
        await reopened.InitializeAsync();

        reopened.GetById(project.Id)!.LifecycleEnabled.Should().BeFalse("an older table gains the column, off for every row");
    }

    [Fact]
    public async Task The_switch_turns_on_and_off_and_a_Drake_reads_it_live()
    {
        var project = Register("shop", lifecycle: false);
        var taskFile = Path.Combine(_dir, "shop", "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(taskFile)!);
        var drake = _drakes.CreateDrake(taskFile, "api", projectId: project.Id);

        drake.LifecycleEnabled!().Should().BeFalse();
        (await _service.SetLifecycleEnabledAsync(project.Id, true)).Should().BeTrue();
        drake.LifecycleEnabled!().Should().BeTrue("the Drake asks the project each time");
        _projects.GetById(project.Id)!.LifecycleEnabled.Should().BeTrue();
        (await _service.SetLifecycleEnabledAsync(project.Id, false)).Should().BeTrue();
        drake.LifecycleEnabled!().Should().BeFalse();
        (await _service.SetLifecycleEnabledAsync("no-such-project", true)).Should().BeFalse();
    }

    [Fact]
    public async Task Dragons_specification_tool_records_the_persons_answer_for_the_new_project()
    {
        var tool = new SpecificationManagementTool(new Dictionary<string, Specification>(), projectsPath: _dir);

        await tool.ExecuteAsync(_dir, new Dictionary<string, object>
            { ["action"] = "create", ["name"] = "without", ["content"] = "# Without", ["lifecycle_layer"] = false });
        await tool.ExecuteAsync(_dir, new Dictionary<string, object>
            { ["action"] = "create", ["name"] = "with", ["content"] = "# With", ["lifecycle_layer"] = "true" });
        var unanswered = await tool.ExecuteAsync(_dir, new Dictionary<string, object>
            { ["action"] = "create", ["name"] = "unanswered", ["content"] = "# Unanswered" });

        (await SpecificationService.ReadLifecycleChoiceAsync(Path.Combine(_dir, "without"))).Should().BeFalse();
        (await SpecificationService.ReadLifecycleChoiceAsync(Path.Combine(_dir, "with"))).Should().BeTrue();
        unanswered.Should().StartWith("Error: lifecycle_layer is required").And.Contain("Ask them");
        File.Exists(Path.Combine(_dir, "unanswered", "specification.md")).Should().BeFalse("no answer, no specification");
    }

    [Fact]
    public async Task Wardens_cancel_tool_cancels_a_task_by_its_tag_in_the_task_file_and_refuses_what_cannot_be_cancelled()
    {
        var project = Register("cancelling");
        var file = Path.Combine(_dir, "cancelling", "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tracker = new TaskTracker();
        var open = tracker.AddTask("[api-1] Build the store");
        var done = tracker.AddTask("[api-2] Docs");
        tracker.UpdateTask(done, TaskStatus.Done, "documentation");
        tracker.SaveToFile(file);
        project.Paths.TaskFiles["api"] = file;
        await _projects.UpdateAsync(project);
        var tool = new CancelTaskTool(_drakes, _service, () => [(project.Id, project.Name)]);

        var cancelled = await tool.ExecuteAsync(_dir, new() { ["project"] = "cancelling", ["task"] = "api-1", ["reason"] = "out of scope" });
        var refused = await tool.ExecuteAsync(_dir, new() { ["project"] = "cancelling", ["task"] = done.Id[..8] });
        var unknown = await tool.ExecuteAsync(_dir, new() { ["project"] = "cancelling", ["task"] = "api-9" });
        var hidden = await new CancelTaskTool(_drakes, _service, () => []).ExecuteAsync(_dir, new() { ["project"] = "cancelling", ["task"] = "api-1" });

        cancelled.Should().StartWith("Cancelled task api-1");
        refused.Should().Contain("is done").And.Contain("cannot be cancelled");
        unknown.Should().Contain("No task 'api-9'");
        hidden.Should().Contain("not found", "another person's project");
        var reloaded = new TaskTracker();
        reloaded.LoadFromFile(file);
        reloaded.GetTaskById(open.Id)!.Status.Should().Be(TaskStatus.Cancelled);
        reloaded.GetTaskById(open.Id)!.ErrorMessage.Should().Be("Cancelled: out of scope");
    }

    [Fact]
    public async Task A_switched_on_projects_plan_is_rendered_when_its_tasks_are_saved_and_when_it_is_switched_on()
    {
        var on = Register("shop");
        var off = Register("notes", lifecycle: false);
        foreach (var project in new[] { on, off })
        {
            var file = Path.Combine(_dir, project.Name, "tasks", "api-tasks.md");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var seed = new TaskTracker();
            seed.AddTask("[api-1] Build the store");
            seed.SaveToFile(file);
            project.Paths.TaskFiles["api"] = file;
            await _projects.UpdateAsync(project);
        }
        var shop = _drakes.CreateDrake(Path.Combine(_dir, "shop", "tasks", "api-tasks.md"), "shop-api", projectId: on.Id);
        var notes = _drakes.CreateDrake(Path.Combine(_dir, "notes", "tasks", "api-tasks.md"), "notes-api", projectId: off.Id);

        shop.GetAllTasks()[0].Status.Should().Be(TaskStatus.Unassigned);
        await shop.SaveTasksToFileAsync();
        await notes.SaveTasksToFileAsync();

        Directory.GetDirectories(Path.Combine(_dir, "shop", "tasks"), "EPIC-001-*").Should().ContainSingle("the layer is on (TASK-212)");
        File.ReadAllText(Path.Combine(_dir, "shop", "tasks", "README.md")).Should().Contain("Build the store");
        File.Exists(Path.Combine(_dir, "shop", "AGENTS.md")).Should().BeTrue("the layer follows the plan's rendering (TASK-213)");
        File.Exists(Path.Combine(_dir, "notes", "AGENTS.md")).Should().BeFalse();
        Directory.GetDirectories(Path.Combine(_dir, "notes", "tasks"), "EPIC-*").Should().BeEmpty("the layer is off");

        await _service.SetLifecycleEnabledAsync(off.Id, true);
        Directory.GetDirectories(Path.Combine(_dir, "notes", "tasks"), "EPIC-001-*").Should().ContainSingle("switched on, rendered at once");

        // A change made with no Drake holding the task (here a cancel through its task file) renders the plan too
        _drakes.RemoveAllDrakesForProject(off.Id);
        var task = new TaskTracker();
        task.LoadFromFile(off.Paths.TaskFiles["api"]);
        (await _drakes.CancelTaskAsync(_projects.GetById(off.Id)!, task.GetAllTasks()[0].Id, "not needed")).Outcome.Should().Be(TaskCancelOutcome.Cancelled);
        File.ReadAllText(Path.Combine(_dir, "notes", "tasks", "README.md")).Should().Contain("| cancelled |");
    }

    private static string Git(string folder, string args)
    {
        using var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", args)
        { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return output;
    }

    private static void Repo(string folder)
    {
        Git(folder, "init -q -b main");
        Git(folder, "config user.email t@example.com");
        Git(folder, "config user.name t");
        Git(folder, "add .");
        Git(folder, "commit -qm base");
    }

    [Fact]
    public async Task A_new_switched_on_project_gets_the_whole_layer_at_its_repository_root_committed()
    {
        var project = Register("cafe");
        var folder = Path.Combine(_dir, "cafe");
        File.WriteAllText(Path.Combine(folder, "specification.md"), "# Café\n\nPrints the menu.\n");
        Repo(folder);

        project.LifecycleCommits.Should().BeTrue("a new project commits its lifecycle files by default (TASK-213)");
        await _service.RefreshLifecycleLayerAsync(project);

        foreach (var file in new[] { "README.md", "AGENTS.md", "CHANGELOG.md", "docs/features/README.md" })
            File.Exists(Path.Combine(folder, file)).Should().BeTrue(file);
        Git(folder, "log --format=%s -1").Trim().Should().Be("docs: the lifecycle layer, by KoboldLair");
        Git(folder, "status --porcelain").Should().BeEmpty("everything it wrote is committed");
    }

    [Fact]
    public async Task An_imported_project_switched_on_gets_only_what_it_lacks_and_leaves_it_for_its_owner_to_commit()
    {
        var source = Path.Combine(_dir, "their-app");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "README.md"), "# Their app\n");
        File.WriteAllText(Path.Combine(source, "app.py"), "print('hi')\n");
        Repo(source);
        var id = _service.RegisterExistingProject("their-app", source, "owner")!;
        _projects.GetById(id)!.LifecycleCommits.Should().BeFalse("an imported repository is its owner's to commit");

        (await _service.SetLifecycleEnabledAsync(id, true)).Should().BeTrue();

        File.ReadAllText(Path.Combine(source, "README.md")).Should().Be("# Their app\n");
        File.Exists(Path.Combine(source, "AGENTS.md")).Should().BeTrue();
        File.Exists(Path.Combine(source, "CHANGELOG.md")).Should().BeTrue();
        Git(source, "log --format=%s -1").Trim().Should().Be("base", "nothing is committed in an imported repository");
        Git(source, "status --porcelain").Should().Contain("AGENTS.md").And.Contain("CHANGELOG.md");

        (await _service.SetLifecycleCommitsAsync(id, true)).Should().BeTrue();
        _projects.GetById(id)!.LifecycleCommits.Should().BeTrue();
        (await _service.SetLifecycleCommitsAsync("no-such-project", true)).Should().BeFalse();
    }

    [Fact]
    public async Task Wardens_tool_shows_and_switches_the_layer_for_the_persons_own_projects()
    {
        var mine = Register("mine", lifecycle: false);
        var theirs = Register("theirs");
        var tool = new LifecycleLayerTool(
            nameOrId => _service.FindProjectByName(nameOrId) ?? _service.GetProject(nameOrId),
            (id, on) => _service.SetLifecycleEnabledAsync(id, on),
            () => [(mine.Id, mine.Name)],
            (id, commits) => _service.SetLifecycleCommitsAsync(id, commits));

        (await tool.ExecuteAsync(_dir, new() { ["action"] = "status", ["project"] = "mine" })).Should().Contain("off");
        (await tool.ExecuteAsync(_dir, new() { ["action"] = "on", ["project"] = "mine" })).Should().Contain("on");
        _projects.GetById(mine.Id)!.LifecycleEnabled.Should().BeTrue();
        (await tool.ExecuteAsync(_dir, new() { ["action"] = "off", ["project"] = "theirs" })).Should().Contain("not found");
        (await tool.ExecuteAsync(_dir, new() { ["action"] = "commits_off", ["project"] = "mine" })).Should().Contain("not commit");
        _projects.GetById(mine.Id)!.LifecycleCommits.Should().BeFalse();
        (await tool.ExecuteAsync(_dir, new() { ["action"] = "status", ["project"] = "mine" })).Should().Contain("does not commit");
        (await tool.ExecuteAsync(_dir, new() { ["action"] = "commits_on", ["project"] = "mine" })).Should().Contain("commits");
        _projects.GetById(mine.Id)!.LifecycleCommits.Should().BeTrue();
        _projects.GetById(theirs.Id)!.LifecycleEnabled.Should().BeTrue("another person's project is out of reach");
    }
}
