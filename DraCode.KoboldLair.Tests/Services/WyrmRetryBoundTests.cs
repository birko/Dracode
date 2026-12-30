using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-319: an unusable Wyrm pre-analysis (TASK-299) leaves the project New, and the service retried it every cycle
/// without end, a model call or two a minute for a model that cannot answer this specification. After
/// <see cref="WyrmProcessingService.MaxUnusablePreAnalyses"/> in a row the project now goes to Failed with the reason, for
/// <c>retry_analysis</c>; a failed model call (an outage) is not an unusable reply, and neither counts nor clears the count.
/// </summary>
public class WyrmRetryBoundTests : IAsyncLifetime
{
    private const string Usable = """{ "AnalysisSummary": "A menu app.", "Constraints": ["No CSS frameworks"] }""";

    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private WyrmFactory _wyrms = null!;

    /// <summary>Answers each call from the next entry: a reply text, or a failed call when null.</summary>
    private sealed class ScriptedModel(Queue<string?> replies) : ILlmProvider
    {
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            var reply = replies.Dequeue();
            return Task.FromResult(reply == null
                ? LlmResponse.Error("503 Service Unavailable", LlmFailure.FromStatusCode(503, null))
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CycleRunner(WyrmFactory wyrms, ProjectService projects, ILlmProvider model)
        : WyrmProcessingService(NullLogger<WyrmProcessingService>.Instance, projects, wyrms)
    {
        protected override WyrmPreAnalysisAgent CreateAgent(Project project) => new(model, new Birko.AI.AgentOptions());
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_wyrmbound_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();

        var config = new KoboldLairConfiguration { ProjectsPath = _dir, DefaultProvider = "ollama" };
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _wyrms = new WyrmFactory(_repo, providers);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config),
            NullLogger<ProjectService>.Instance, new GitService(), config);
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<string> NewProject()
    {
        var folder = Path.Combine(_dir, "menu");
        Directory.CreateDirectory(folder);
        var specPath = Path.Combine(folder, "specification.md");
        await File.WriteAllTextAsync(specPath, "# Menu");
        var project = new Project
        {
            Name = "menu", OwnerId = "o", Status = ProjectStatus.New, ExecutionState = ProjectExecutionState.Running,
            Agents = { Wyrm = { Enabled = true } },
            Paths = { Specification = specPath, Output = folder }
        };
        await _repo.AddAsync(project);
        return project.Id;
    }

    private Project Read(string id) => _projects.GetProject(id)!;

    /// <summary>One cycle per entry: "" is an unusable (empty) reply, null a failed model call.</summary>
    private async Task Cycles(string id, CycleRunner wyrm, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (Read(id).Status != ProjectStatus.New)
                return;
            await wyrm.RunAsync();
        }
    }

    [Fact]
    public async Task Three_unusable_pre_analyses_in_a_row_fail_the_project_and_retry_analysis_starts_it_afresh()
    {
        var id = await NewProject();
        var wyrm = new CycleRunner(_wyrms, _projects, new ScriptedModel(new(["", "", "", "", ""])));

        await Cycles(id, wyrm, 2);
        Read(id).Status.Should().Be(ProjectStatus.New, "two unusable replies are not yet the limit");

        await Cycles(id, wyrm, 1);
        Read(id).Status.Should().Be(ProjectStatus.Failed);
        Read(id).Tracking.ErrorMessage.Should().Contain("3 times in a row").And.Contain("retry_analysis");

        await Cycles(id, wyrm, 1);
        Read(id).Status.Should().Be(ProjectStatus.Failed, "a failed project is not pre-analysed again");

        _projects.RetryAnalysis(id).Should().BeTrue();
        await Cycles(id, wyrm, 1);
        Read(id).Status.Should().Be(ProjectStatus.New, "the retried project's count starts afresh");
    }

    [Fact]
    public async Task Failed_model_calls_never_fail_the_project()
    {
        var id = await NewProject();
        var wyrm = new CycleRunner(_wyrms, _projects, new ScriptedModel(new([null, null, null, null, null])));

        await Cycles(id, wyrm, 5);

        Read(id).Status.Should().Be(ProjectStatus.New, "an outage ends; the project waits for it");
        Read(id).Tracking.ErrorMessage.Should().Contain("model call failed");
    }

    [Fact]
    public async Task A_failed_model_call_between_unusable_replies_neither_counts_nor_clears_the_count()
    {
        var id = await NewProject();
        var wyrm = new CycleRunner(_wyrms, _projects, new ScriptedModel(new(["", "", null, ""])));

        await Cycles(id, wyrm, 3);
        Read(id).Status.Should().Be(ProjectStatus.New);

        await Cycles(id, wyrm, 1);
        Read(id).Status.Should().Be(ProjectStatus.Failed, "the third unusable reply in a row, the outage aside");
    }

    [Fact]
    public async Task A_usable_pre_analysis_clears_the_count()
    {
        var id = await NewProject();
        var wyrm = new CycleRunner(_wyrms, _projects, new ScriptedModel(new(["", "", Usable, "", ""])));

        await Cycles(id, wyrm, 3);
        Read(id).Status.Should().Be(ProjectStatus.WyrmAssigned);

        // The specification changed and the project is pre-analysed again
        _projects.UpdateProjectStatus(id, ProjectStatus.New);
        await Cycles(id, wyrm, 2);
        Read(id).Status.Should().Be(ProjectStatus.New, "two unusable replies since the usable one");
    }
}
