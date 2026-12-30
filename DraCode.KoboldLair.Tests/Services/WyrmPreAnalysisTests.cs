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
/// TASK-299 (CR-30): Wyrm's pre-analysis read an empty reply as <c>{}</c>, and its service replaced any failure (no JSON,
/// JSON that did not parse, a failed model call) with a default recommendation carrying no constraints, then moved the
/// project on to Wyvern. Wyrm's constraints are what Kobolds are held to, so an unusable pre-analysis now throws: one
/// repair is asked for a reply that is not valid JSON (as Wyvern's, TASK-265), a recommendation with no summary is
/// unusable, and the project stays New with the reason in its error message, for the next cycle to retry.
/// </summary>
public class WyrmPreAnalysisTests : IAsyncLifetime
{
    private const string Good = """{ "AnalysisSummary": "A menu app.", "Constraints": ["No CSS frameworks"] }""";

    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private WyrmFactory _wyrms = null!;

    private sealed class ScriptedProvider(params string[] replies) : ILlmProvider
    {
        private int _next;
        public List<string?> Messages { get; } = new();
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Messages.Add(messages.Last().Content?.ToString());
            var reply = replies[Math.Min(_next++, replies.Length - 1)];
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CycleRunner(WyrmFactory wyrms, ProjectService projects, ILlmProvider model)
        : WyrmProcessingService(NullLogger<WyrmProcessingService>.Instance, projects, wyrms)
    {
        protected override WyrmPreAnalysisAgent CreateAgent(Project project) => new(model, new Birko.AI.AgentOptions());
        // A cycle starts each project's pre-analysis and returns (TASK-322); the test reads its result once it ended
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_wyrm_test_{Guid.NewGuid():N}");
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
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Wyrm_reads_the_ready_features_the_most_important_first_and_is_told_which_are_drafts()
    {
        // TASK-386: the features file was parsed by hand and none ever reached Wyrm
        var folder = Path.Combine(_dir, "menu");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "specification.md");
        await File.WriteAllTextAsync(path, "# Menu");
        await SpecificationService.PersistFeaturesAsync(new Specification
        {
            Name = "menu", ProjectFolder = folder, Features =
            [
                new() { Name = "Prices", Description = "Show prices", Priority = "medium", Status = Models.Tasks.FeatureStatus.Ready },
                new() { Name = "Orders", Description = "Take orders", Priority = "critical", Status = Models.Tasks.FeatureStatus.Ready },
                new() { Name = "Coupons", Description = "Take coupons" },
                new() { Name = "Old", Description = "Built", Status = Models.Tasks.FeatureStatus.Completed }
            ]
        });
        var project = _projects.RegisterProject("menu", path, "owner");
        _projects.UpdateProjectStatus(project.Id, ProjectStatus.New);
        var model = new ScriptedProvider(Good);

        await new CycleRunner(_wyrms, _projects, model).RunAsync();

        _repo.GetById(project.Id)!.Status.Should().Be(ProjectStatus.WyrmAssigned);
        model.Messages[0].Should().Contain("- **Orders** (Priority: critical): Take orders\n- **Prices** (Priority: medium): Show prices")
            .And.NotContain("**Old**").And.NotContain("Take coupons").And.Contain("still being drafted").And.Contain("- Coupons");
    }

    private static WyrmPreAnalysisAgent Wyrm(ScriptedProvider model) => new(model, new Birko.AI.AgentOptions());

    [Fact]
    public async Task An_empty_reply_is_no_recommendation()
    {
        var act = () => Wyrm(new ScriptedProvider("")).RecommendAsync("# Menu");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_reply_that_is_not_valid_json_is_repaired_once_with_the_parsers_error()
    {
        var model = new ScriptedProvider("""{ "AnalysisSummary": "A "menu" app." }""", Good);

        var recommendation = await Wyrm(model).RecommendAsync("# Menu");

        recommendation.Constraints.Should().Equal("No CSS frameworks");
        model.Messages.Should().HaveCount(2);
        model.Messages[1].Should().Contain("not valid JSON").And.Contain("The parser says:").And.Contain("A \"menu\" app.");
    }

    [Fact]
    public async Task A_repair_that_is_still_not_valid_json_fails_the_pre_analysis()
    {
        var broken = """{ "AnalysisSummary": "A "menu" app." }""";
        var model = new ScriptedProvider(broken, broken, Good);

        var act = () => Wyrm(model).RecommendAsync("# Menu");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*even after a repair*");
        model.Messages.Should().HaveCount(2, "one repair, never a third call");
    }

    [Fact]
    public async Task A_recommendation_with_no_summary_is_unusable()
    {
        var act = () => Wyrm(new ScriptedProvider("""{ "AnalysisSummary": " ", "Constraints": ["x"] }""")).RecommendAsync("# Menu");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no analysis summary*");
    }

    [Fact]
    public async Task A_usable_reply_is_the_recommendation()
    {
        var recommendation = await Wyrm(new ScriptedProvider(Good)).RecommendAsync("# Menu");

        recommendation.AnalysisSummary.Should().Be("A menu app.");
        recommendation.Constraints.Should().Equal("No CSS frameworks");
    }

    private async Task<Project> NewProject()
    {
        var folder = Path.Combine(_dir, "menu");
        Directory.CreateDirectory(folder);
        var specPath = Path.Combine(folder, "specification.md");
        await File.WriteAllTextAsync(specPath, "# Menu\n\nNo CSS frameworks.");
        var project = new Project
        {
            Name = "menu",
            OwnerId = Guid.NewGuid().ToString(),
            Status = ProjectStatus.New,
            ExecutionState = ProjectExecutionState.Running,
            Agents = { Wyrm = { Enabled = true } },
            Paths = { Specification = specPath, Output = folder }
        };
        await _repo.AddAsync(project);
        return project;
    }

    [Fact]
    public async Task A_project_with_Wyrm_off_goes_on_to_its_analysis_with_no_pre_analysis_made()
    {
        var project = await NewProject();
        await new CycleRunner(_wyrms, _projects, new ScriptedProvider("")).RunAsync();
        _projects.GetProject(project.Id)!.Tracking.ErrorMessage.Should().NotBeNull();
        await _projects.SetAgentEnabledAsync(project.Id, "wyrm", false);

        await new CycleRunner(_wyrms, _projects, new ScriptedProvider(Good)).RunAsync();

        var stored = _projects.GetProject(project.Id)!;
        stored.Status.Should().Be(ProjectStatus.WyrmAssigned);
        stored.Tracking.ErrorMessage.Should().BeNull("the failed pre-analysis no longer matters");
        File.Exists(Path.Combine(project.Paths.Output, "wyrm-recommendation.json")).Should().BeFalse("no model was asked");
    }

    [Fact]
    public async Task A_project_whose_pre_analysis_is_unusable_stays_new_with_the_reason_and_gets_no_recommendation()
    {
        var project = await NewProject();
        var recommendationFile = Path.Combine(project.Paths.Output, "wyrm-recommendation.json");

        await new CycleRunner(_wyrms, _projects, new ScriptedProvider("")).RunAsync();

        var stored = _projects.GetProject(project.Id)!;
        stored.Status.Should().Be(ProjectStatus.New, "the next cycle retries it");
        stored.Tracking.ErrorMessage.Should().StartWith("Wyrm pre-analysis failed:");
        File.Exists(recommendationFile).Should().BeFalse("no default recommendation stands in for Wyrm's");

        await new CycleRunner(_wyrms, _projects, new ScriptedProvider(Good)).RunAsync();

        stored = _projects.GetProject(project.Id)!;
        stored.Status.Should().Be(ProjectStatus.WyrmAssigned);
        stored.Tracking.ErrorMessage.Should().BeNull();
        File.ReadAllText(recommendationFile).Should().Contain("No CSS frameworks");
    }
}
