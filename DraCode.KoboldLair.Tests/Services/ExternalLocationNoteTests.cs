using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-326: Kobolds of an imported project are told how to treat a new location outside it (TASK-300): to confirm it
/// with <c>ask_human</c> when the Drake runs plans, where that tool is offered, and not to create it otherwise. The note's
/// text was tested, not the Drake's choice of note, which these tests pin through a summoned Kobold.
/// </summary>
public class ExternalLocationNoteTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlProjectRepository _projects = null!;
    private KoboldFactory _kobolds = null!;
    private Project _project = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_extnote_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in.");
        _projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _projects.InitializeAsync();
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        };
        _kobolds = new KoboldFactory(_projects, NullLoggerFactory.Instance, config);
        _project = new Project
        {
            Name = "shop", OwnerId = "o", Status = ProjectStatus.InProgress,
            Paths = { Specification = Path.Combine(_dir, "specification.md"), Output = _dir },
            Metadata = { ["IsExistingProject"] = "true", ["SourcePath"] = Path.Combine(_dir, "src") }
        };
        await _projects.AddAsync(_project);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private async Task<string> ContextOfAKoboldSummonedBy(bool planning)
    {
        var tracker = new TaskTracker();
        var drake = planning
            ? new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
                specificationPath: _project.Paths.Specification, projectId: _project.Id, projectRepository: _projects,
                planService: new KoboldPlanService(_dir, projectRepository: _projects),
                plannerAgent: new KoboldPlannerAgent(new NoModel(), new AgentOptions { WorkingDirectory = _dir }),
                planningEnabled: true)
            : new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
                specificationPath: _project.Paths.Specification, projectId: _project.Id, projectRepository: _projects,
                planningEnabled: false);
        drake.PlanningEnabled.Should().Be(planning);
        var task = tracker.AddTask("[api-1] Build the sign-in endpoint");

        var kobold = await drake.SummonKoboldAsync(task, "coding");

        kobold.Should().NotBeNull();
        return kobold!.SpecificationContext ?? "";
    }

    [Fact]
    public async Task With_plan_runs_a_Kobold_of_an_imported_project_is_told_to_confirm_a_new_location_with_ask_human()
    {
        var context = await ContextOfAKoboldSummonedBy(planning: true);

        context.Should().Contain(Drake.ExternalLocationNote(canAskHuman: true));
    }

    [Fact]
    public async Task Without_plan_runs_it_is_told_not_to_create_one()
    {
        var context = await ContextOfAKoboldSummonedBy(planning: false);

        context.Should().Contain(Drake.ExternalLocationNote(canAskHuman: false))
            .And.NotContain("ask_human", "a planless run is not offered ask_human");
    }
}
