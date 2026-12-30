using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A features sidecar or <c>project-conventions.json</c> that does not parse is an error the project shows, never an
/// empty document the next save writes over it (TASK-343).
/// </summary>
public class UnreadableProjectFilesTests : IAsyncLifetime
{
    private const string Name = "menu";
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private WyrmFactory _wyrms = null!;
    private SpecificationService _specs = null!;

    private string Folder => Path.Combine(_dir, Name);
    private string Sidecar => Path.Combine(Folder, SpecificationService.FeaturesFileName);
    private string SpecPath => Path.Combine(Folder, SpecificationService.SpecFileName);
    private string Records => Path.Combine(Folder, ProjectConventions.FileName);

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_unreadable_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        var config = new KoboldLairConfiguration { ProjectsPath = _dir, DefaultProvider = "ollama" };
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _wyrms = new WyrmFactory(_repo, providers);
        _projects = new ProjectService(_repo, new WyvernFactory(providers, _repo, config), NullLogger<ProjectService>.Instance,
            new GitService(), config);
        _specs = new SpecificationService(_dir);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Project> SeedAsync(ProjectStatus status = ProjectStatus.New)
    {
        await _specs.SaveContentAsync(Name, "# Menu\n\n- Use snake_case.\n");
        await _specs.WithSpecificationAsync(Name, async spec =>
        {
            spec!.WithFeatures(f => f.Add(new Feature { Name = "Ordering", Description = "Customers order", Status = FeatureStatus.Ready }));
            await SpecificationService.PersistFeaturesAsync(spec);
            return true;
        });
        await ProjectConventions.SaveAsync(Folder, ProjectConventions.Merge(new(), "Use snake_case.",
            [new ProjectRecordDraft { Kind = "convention", Text = "snake_case", Source = "Use snake_case." }], [], DateTime.UtcNow));
        var project = _projects.RegisterProject(Name, SpecPath, "owner", lifecycleEnabled: true);
        project.Status = status;
        project.ExecutionState = ProjectExecutionState.Running;
        _repo.Update(project);
        return project;
    }

    /// <summary>Cuts the file off half way, as a kill in the middle of an in-place write does; returns what is left.</summary>
    private static string Truncate(string path)
    {
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text[..(text.Length / 2)]);
        return File.ReadAllText(path);
    }

    private string? Error(string id) => _projects.GetProject(id)!.Tracking.ErrorMessage;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"specificationVersion\": \"two\", \"features\": [] }")]
    public async Task A_features_file_that_does_not_parse_is_never_loaded_as_empty_nor_saved_over(string? content)
    {
        await SeedAsync();
        if (content == null) Truncate(Sidecar); else File.WriteAllText(Sidecar, content);
        var left = File.ReadAllText(Sidecar);
        var held = new Specification { Name = Name, FilePath = SpecPath, ProjectFolder = Folder, Version = 7 };

        Func<Task>[] attempts =
        [
            () => _specs.LoadByNameAsync(Name),
            () => SpecificationService.LoadFeaturesAsync(held, Folder),
            () => SpecificationService.EnsureIdAsync(held, null),
            () => SpecificationService.PersistFeaturesAsync(held),
            () => _specs.SaveContentAsync(Name, "# Another menu"),
            () => _specs.AppendDefinitionAsync(Name, "Currency?", "EUR"),
        ];
        foreach (var attempt in attempts)
            (await attempt.Should().ThrowAsync<ProjectFileUnreadableException>()).Which.Message.Should().Contain("specification.features.json");

        File.ReadAllText(Sidecar).Should().Be(left);
        File.ReadAllText(SpecPath).Should().Contain("snake_case", "a refused save does not write the text either");
        held.Version.Should().Be(7, "a failed load leaves the specification as it was");
    }

    [Fact]
    public async Task Dragons_tools_refuse_and_change_nothing()
    {
        await SeedAsync();
        var cache = new Dictionary<string, Specification>();
        var tool = new SpecificationManagementTool(cache, projectsPath: _dir);
        Task<string> Run(Tool t, params (string Key, object Value)[] args) => t.ExecuteAsync(".", args.ToDictionary(a => a.Key, a => a.Value));
        (await Run(tool, ("action", "load"), ("name", Name))).Should().StartWith("✅");
        var left = Truncate(Sidecar);

        (await Run(tool, ("action", "update"), ("name", Name), ("content", "# Gone for good"))).Should().StartWith("Error").And.Contain("not valid JSON");
        var create = () => Run(new FeatureManagementTool(cache), ("action", "create"), ("specification_name", Name),
            ("feature_name", "Pay"), ("description", "Pay the bill"));
        await create.Should().ThrowAsync<ProjectFileUnreadableException>("the agent hands a tool's exception to the model as its error");

        File.ReadAllText(Sidecar).Should().Be(left);
        File.ReadAllText(SpecPath).Should().Contain("snake_case");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_layers_refresh_keeps_what_it_rendered_and_shows_the_error_until_the_file_reads_again(bool features)
    {
        var project = await SeedAsync();
        await _projects.RefreshLifecycleLayerAsync(project);
        var idea = Path.Combine(Folder, "docs", "features", "FEATURE-001-ordering", "idea.md");
        File.Exists(idea).Should().BeTrue("the layer renders the feature");
        var guide = File.ReadAllText(Path.Combine(Folder, "AGENTS.md"));
        var file = features ? Sidecar : Records;
        var whole = File.ReadAllText(file);
        Truncate(file);

        await _projects.RefreshLifecycleLayerAsync(project);

        File.Exists(idea).Should().BeTrue("no feature folder is deleted because of an unreadable file");
        File.ReadAllText(Path.Combine(Folder, "AGENTS.md")).Should().Be(guide);
        Error(project.Id).Should().Contain(Path.GetFileName(file));

        File.WriteAllText(file, whole);
        await _projects.RefreshLifecycleLayerAsync(project);
        Error(project.Id).Should().BeNull();
    }

    [Fact]
    public async Task Another_error_of_the_project_is_not_cleared_by_a_refresh()
    {
        var project = await SeedAsync();
        _projects.UpdateProjectStatus(project.Id, ProjectStatus.Failed, "Verification gave up");

        await _projects.RefreshLifecycleLayerAsync(project);

        Error(project.Id).Should().Be("Verification gave up");
    }

    [Fact]
    public async Task The_analysis_waits_and_shows_the_error_instead_of_stopping_the_cycle()
    {
        var project = await SeedAsync(ProjectStatus.WyrmAssigned);
        var whole = File.ReadAllText(Sidecar);
        Truncate(Sidecar);

        (await _projects.AnalysisWaitsOnPersonAsync(project.Id)).Should().BeTrue();
        Error(project.Id).Should().Contain("specification.features.json");

        File.WriteAllText(Sidecar, whole);
        (await _projects.AnalysisWaitsOnPersonAsync(project.Id)).Should().BeFalse();
        Error(project.Id).Should().BeNull();
    }

    private sealed class Model(string reply) : ILlmProvider
    {
        public int Calls { get; private set; }
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Wyrm(WyrmFactory wyrms, ProjectService projects, ILlmProvider model)
        : WyrmProcessingService(NullLogger<WyrmProcessingService>.Instance, projects, wyrms)
    {
        protected override WyrmPreAnalysisAgent CreateAgent(Project project) => new(model, new Birko.AI.AgentOptions());
        public async Task RunAsync() { await ExecuteCycleAsync(CancellationToken.None); await WhenIdleAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wyrm_does_not_run_on_or_merge_into_an_unreadable_file(bool features)
    {
        var project = await SeedAsync();
        var file = features ? Sidecar : Records;
        var left = Truncate(file);
        var model = new Model("""{ "AnalysisSummary": "A menu.", "Records": [{ "Kind": "convention", "Text": "New", "Source": "Use snake_case." }] }""");

        await new Wyrm(_wyrms, _projects, model).RunAsync();

        model.Calls.Should().Be(0, "nothing is asked of a model that would be told there are no features or records");
        File.ReadAllText(file).Should().Be(left);
        Error(project.Id).Should().Contain(Path.GetFileName(file));
        _projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.New);
    }

    [Fact]
    public async Task Records_that_become_unreadable_during_the_analysis_are_not_merged_over()
    {
        await SeedAsync();
        var left = Truncate(Records);

        var apply = () => ProjectConventions.ApplyAsync(Folder, "Use snake_case.",
            new WyrmRecommendation { Records = [new ProjectRecordDraft { Kind = "convention", Text = "New", Source = "Use snake_case." }] }, DateTime.UtcNow);

        await apply.Should().ThrowAsync<ProjectFileUnreadableException>();
        File.ReadAllText(Records).Should().Be(left);
    }

    [Fact]
    public async Task Reading_while_the_files_are_saved_sees_one_whole_version_or_another()
    {
        await SeedAsync();
        var spec = (await _specs.LoadByNameAsync(Name))!;
        spec.WithFeatures(f => { for (var i = 0; i < 300; i++) f.Add(new Feature { Name = $"F{i}", Description = new string('x', 500) }); });
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            var reads = 0;
            while (!stop.IsCancellationRequested)
            {
                var read = new Specification();
                await SpecificationService.LoadFeaturesAsync(read, Folder);
                read.Features.Count.Should().BeOneOf(1, 301);
                reads++;
                await Task.Delay(1);
            }
            return reads;
        });
        try
        {
            for (var i = 0; i < 60; i++)
                await SpecificationService.PersistFeaturesAsync(spec);
        }
        finally { stop.Cancel(); }

        (await reader).Should().BePositive();
        Directory.GetFiles(Folder, "*.tmp").Should().BeEmpty();
    }
}
