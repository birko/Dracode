using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// What runs in each project (TASK-046), as <c>GET /api/v1/agents/active</c> and Warden's <c>agent_status</c> show it:
/// a project is listed while it has a Drake or an active Kobold; each Drake with its task file and its tasks done,
/// working and waiting; each active Kobold with its type and task.
/// </summary>
public class AgentStatusServiceTests : IAsyncLifetime
{
    private string _dir = null!;
    private KoboldFactory _kobolds = null!;
    private DrakeFactory _drakes = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_agentstatus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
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
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, config);
        _drakes = new DrakeFactory(_kobolds, providers, config, NullLoggerFactory.Instance, projectRepository: projects);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>A task file with one task done, one working and one waiting.</summary>
    private string TaskFile(string area)
    {
        var file = Path.Combine(_dir, $"{area}-tasks.md");
        var tracker = new TaskTracker();
        tracker.UpdateTask(tracker.AddTask($"[{area}-1] Lay out the menu"), TaskStatus.Done, "coding");
        tracker.UpdateTask(tracker.AddTask($"[{area}-2] Price the dishes"), TaskStatus.Working, "coding");
        tracker.AddTask($"[{area}-3] Print the menu");
        tracker.SaveToFile(file);
        return file;
    }

    [Fact]
    public void A_project_with_a_drake_is_listed_with_the_drakes_task_file_and_its_tasks()
    {
        var withDrake = new Project { Name = "menu", Status = ProjectStatus.InProgress };
        var idle = new Project { Name = "idle" };
        var file = TaskFile("api");
        // As created, before a reload's orphan recovery reopens the working task (no Kobold of this test holds it)
        _drakes.CreateDrake(file, "menu:api", projectId: withDrake.Id);

        var running = new AgentStatusService(_kobolds, _drakes).Running(new[] { withDrake, idle });

        running.Should().ContainSingle("a project with nothing running is not listed");
        var info = running[0];
        info.ProjectId.Should().Be(withDrake.Id);
        info.ProjectStatus.Should().Be("InProgress");
        info.ActiveDrakes.Should().Be(1);
        info.ActiveKobolds.Should().Be(0, "a Drake alone keeps the project listed");
        var drakeInfo = info.Drakes.Should().ContainSingle().Subject;
        drakeInfo.Name.Should().Be("api-tasks", "a Drake is named after its task file");
        drakeInfo.TaskFile.Should().Be(file);
        (drakeInfo.TotalTasks, drakeInfo.CompletedTasks, drakeInfo.WorkingTasks, drakeInfo.PendingTasks)
            .Should().Be((3, 1, 1, 1));
    }

    [Fact]
    public async Task Kobolds_and_drakes_are_counted_per_project()
    {
        var menu = new Project { Name = "menu" };
        var billing = new Project { Name = "billing" };
        var drake = _drakes.CreateDrake(TaskFile("api"), "menu:api", projectId: menu.Id);
        await drake.ReloadTasksFromFileAsync();
        _kobolds.CreateKobold("ollama", "csharp", projectId: menu.Id).AssignTask(Guid.NewGuid(), "Price the dishes", menu.Id);
        _kobolds.CreateKobold("ollama", "react", projectId: billing.Id).AssignTask(Guid.NewGuid(), "Draw the invoice", billing.Id);

        var service = new AgentStatusService(_kobolds, _drakes);
        var forMenu = service.For(menu);
        var forBilling = service.For(billing);

        (forMenu.ActiveDrakes, forMenu.ActiveKobolds, forMenu.AssignedKobolds).Should().Be((1, 1, 1));
        forMenu.Kobolds.Single().AgentType.Should().Be("csharp");
        (forBilling.ActiveDrakes, forBilling.ActiveKobolds).Should().Be((0, 1));
        forBilling.Kobolds.Single().TaskDescription.Should().Be("Draw the invoice");
    }
}
