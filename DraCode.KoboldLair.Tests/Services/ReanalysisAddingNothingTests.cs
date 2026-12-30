using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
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
/// A changed specification that needs no new task (TASK-354): the model answers with no areas, as it is asked to, and the
/// project keeps its tasks and goes on. It used to go to Failed. A first analysis with no tasks still fails.
/// </summary>
public class ReanalysisAddingNothingTests : IAsyncLifetime
{
    private const string Planned =
        "{\"projectName\":\"p\",\"structure\":{\"architectureNotes\":\"one script\"},\"requirementsCoverage\":{\"greet\":\"cli-1\"}," +
        "\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"greet\",\"description\":\"Write greet.py\",\"agentType\":\"python\"}]}]}";
    private const string NothingToAdd =
        "{\"projectName\":\"p\",\"structure\":{\"architectureNotes\":\"one script\"},\"constraints\":[\"No network\"],\"areas\":[]}";

    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private DrakeFactory _drakes = null!;
    private string _id = null!;
    private readonly ScriptedProvider _model = new();

    private sealed class ScriptedProvider : ILlmProvider
    {
        public readonly Queue<(string Text, string Stop)> Replies = new();
        public readonly List<string> Requests = new();
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.Last(m => m.Role == "user").Content?.ToString() ?? "");
            var (text, stop) = Replies.Dequeue();
            return Task.FromResult(new LlmResponse
            {
                StopReason = stop, Content = new List<ContentBlock> { new() { Type = "text", Text = text } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CycleRunner(ProjectService projects, DrakeFactory drakes)
        : DrakeExecutionService(NullLogger<DrakeExecutionService>.Instance, projects, drakes)
    {
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reanalysis_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "p"));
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
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: _repo);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config) { AnalyzerProviderOverride = () => _model },
            NullLogger<ProjectService>.Instance, new GitService(), config, _drakes);

        File.WriteAllText(SpecPath, "# p\n\nA script greet.py that prints Hello.");
        var project = _projects.RegisterProject("p", SpecPath, Guid.NewGuid().ToString());
        project.Status = ProjectStatus.WyrmAssigned;
        _repo.Update(project);
        _id = project.Id;
    }

    public Task DisposeAsync()
    {
        _drakes.RemoveAllDrakesForProject(_id);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private string SpecPath => Path.Combine(_dir, "p", "specification.md");
    private Project Project => _repo.GetById(_id)!;
    private string TaskFile => Project.Paths.TaskFiles["cli"];

    private async Task PlanAsync()
    {
        _model.Replies.Enqueue((Planned, "end_turn"));
        await _projects.AnalyzeProjectAsync(_id);
        Project.Status.Should().Be(ProjectStatus.Analyzed);
        await File.WriteAllTextAsync(SpecPath, "# p\n\nA script, greet.py, that prints Hello.");
        _projects.MarkSpecificationModified(Project.Paths.Specification);
        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
    }

    [Fact]
    public async Task An_analysis_made_with_Wyrm_off_is_finished_like_any_other()
    {
        // TASK-377: it stayed WyrmAssigned, so the service made the whole analysis again every cycle
        await _projects.SetAgentEnabledAsync(_id, "wyrm", false);
        _model.Replies.Enqueue((Planned, "end_turn"));

        await _projects.AnalyzeProjectAsync(_id);

        Project.Status.Should().Be(ProjectStatus.Analyzed);
        Project.Timestamps.AnalyzedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reanalysis_with_nothing_to_add_keeps_the_projects_tasks_and_goes_on(bool inParts)
    {
        await PlanAsync();
        var tasksBefore = await File.ReadAllTextAsync(TaskFile);
        if (inParts)
        {
            _model.Replies.Enqueue(("{ \"projectName\": \"p\", \"areas\": [", "max_tokens"));
            _model.Replies.Enqueue((NothingToAdd.Replace("\"areas\":[]", "\"areas\":[],\"requirements\":[\"greet\"]"), "end_turn"));
        }
        else
        {
            _model.Replies.Enqueue((NothingToAdd, "end_turn"));
        }

        var analysis = await _projects.AnalyzeProjectAsync(_id);

        Project.Status.Should().Be(ProjectStatus.Analyzed);
        Project.Tracking.ErrorMessage.Should().BeNullOrEmpty();
        Project.Tracking.PendingAreas.Should().BeEmpty();
        Project.Paths.TaskFiles.Should().ContainKey("cli");
        (await File.ReadAllTextAsync(TaskFile)).Should().Be(tasksBefore);
        analysis.Constraints.Should().Contain("No network", "the rest of the analysis is the new one");
        (await File.ReadAllTextAsync(Path.Combine(Project.Paths.Output, "analysis.json")))
            .Should().Contain("Write greet.py", "the planned tasks' descriptions are kept").And.Contain("\"greet\": \"cli-1\"");
        _model.Requests[1].Should().Contain("create tasks only for what the specification asks and none of these covers");
    }

    [Fact]
    public async Task A_reanalysis_whose_reply_is_no_analysis_still_fails()
    {
        await PlanAsync();
        _model.Replies.Enqueue(("{}", "end_turn"));

        await FluentActions.Awaiting(() => _projects.AnalyzeProjectAsync(_id)).Should().ThrowAsync<InvalidOperationException>();

        Project.Status.Should().Be(ProjectStatus.Failed);
    }

    [Fact]
    public async Task A_reanalysis_with_no_task_for_a_waiting_feature_still_fails()
    {
        await PlanAsync();
        var spec = (await ProjectService.LoadSpecificationForAnalysisAsync(Project))!;
        spec.Features.Add(new Feature { Id = "f-1", Name = "Farewell", Description = "Print Bye", Status = FeatureStatus.Ready });
        await SpecificationService.PersistFeaturesAsync(spec);
        _model.Replies.Enqueue((NothingToAdd, "end_turn"));

        await FluentActions.Awaiting(() => _projects.AnalyzeProjectAsync(_id)).Should().ThrowAsync<InvalidOperationException>();

        Project.Status.Should().Be(ProjectStatus.Failed);
    }

    [Fact]
    public async Task A_first_analysis_with_no_tasks_still_fails_with_its_reason()
    {
        _model.Replies.Enqueue((NothingToAdd, "end_turn"));

        await FluentActions.Awaiting(() => _projects.AnalyzeProjectAsync(_id)).Should().ThrowAsync<InvalidOperationException>();

        Project.Status.Should().Be(ProjectStatus.Failed);
        Project.Tracking.ErrorMessage.Should().Contain("contained no tasks");
    }

    [Fact]
    public async Task A_finished_project_whose_change_needs_no_task_finishes_again()
    {
        await PlanAsync();
        var tracker = new TaskTracker();
        tracker.LoadFromFile(TaskFile);
        tracker.UpdateTask(tracker.GetAllTasks().Single(), TaskStatus.Done);
        tracker.SaveToFile(TaskFile);
        _model.Replies.Enqueue((NothingToAdd, "end_turn"));
        await _projects.AnalyzeProjectAsync(_id);
        await _repo.SetAgentEnabledAsync(_id, "drake", true);

        await new CycleRunner(_projects, _drakes).RunAsync();

        Project.Status.Should().Be(ProjectStatus.AwaitingVerification, "no area needs a Drake, and every task is done");
    }
}
