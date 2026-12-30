using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A changed specification is analysed whenever the project was past its analysis, also while it is verified or analysed,
/// and the person is told when, or why not (TASK-385).
/// </summary>
public class ChangedSpecificationTests : IAsyncLifetime
{
    private const string Planned =
        "{\"projectName\":\"p\",\"structure\":{\"architectureNotes\":\"one script\"},\"requirementsCoverage\":{\"greet\":\"cli-1\"}," +
        "\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"greet\",\"description\":\"Write greet.py\",\"agentType\":\"python\"}]}]}";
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
        public Action? OnRequest;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.Last(m => m.Role == "user").Content?.ToString() ?? "");
            OnRequest?.Invoke();
            var (text, stop) = Replies.Dequeue();
            return Task.FromResult(new LlmResponse
            {
                StopReason = stop, Content = new List<ContentBlock> { new() { Type = "text", Text = text } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_changedspec_{Guid.NewGuid():N}");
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
    private void Edit() =>
        _said = _projects.MarkSpecificationModified(Project.Paths.Specification);

    private string _said = "";

    private WyvernVerificationService Verifier() => new(NullLogger<WyvernVerificationService>.Instance, _projects,
        new ConfigurationBuilder().Build());

    /// <summary>A project awaiting verification whose step says it began, then waits for <c>go</c> and ends with an exit code.</summary>
    private string Verifying(int exitCode)
    {
        var workspace = ProjectWorkspace.For(Project);
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(Project.Paths.Output, "wyrm-recommendation.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            VerificationSteps = new[]
            {
                new
                {
                    CheckType = "test", Priority = "Critical", TimeoutSeconds = 60,
                    Command = $"echo x > began; for i in $(seq 1 300); do test -f go && break; sleep 0.1; done; exit {exitCode}"
                }
            }
        }));
        _projects.UpdateProjectStatus(_id, ProjectStatus.AwaitingVerification);
        return workspace;
    }

    [Theory]
    [InlineData(ProjectStatus.Analyzed)]
    [InlineData(ProjectStatus.InProgress)]
    [InlineData(ProjectStatus.AwaitingVerification)]
    [InlineData(ProjectStatus.Verified)]
    [InlineData(ProjectStatus.Completed)]
    public void A_change_after_the_analysis_is_analysed(ProjectStatus status)
    {
        _projects.UpdateProjectStatus(_id, status);

        Edit();

        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
        _said.Should().Contain("60 seconds");
    }

    [Theory]
    [InlineData(0)] // it completed the project
    [InlineData(3)] // it filed a fix task and put the project back to work
    [InlineData(127)] // it gave up and failed the project
    public async Task A_verification_going_on_when_the_specification_changes_decides_nothing(int exitCode)
    {
        var workspace = Verifying(exitCode);
        var run = Verifier().RunVerificationAsync(Project, CancellationToken.None);
        for (var i = 0; i < 300 && !File.Exists(Path.Combine(workspace, "began")); i++)
            await Task.Delay(100);
        File.Exists(Path.Combine(workspace, "began")).Should().BeTrue("the step is running");

        Edit();
        await File.WriteAllTextAsync(Path.Combine(workspace, "go"), "");
        await run.WaitAsync(TimeSpan.FromSeconds(90));

        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
        Project.VerificationStatus.Should().Be(VerificationStatus.NotStarted);
        Project.VerificationReport.Should().BeNullOrEmpty();
        Project.VerificationChecks.Should().BeEmpty();
        Project.Paths.TaskFiles.Should().NotContainKey(VerificationFixTasks.AreaName);
        File.Exists(Path.Combine(Project.Paths.Output, "tasks", VerificationFixTasks.FileName)).Should().BeFalse();
    }

    [Fact]
    public async Task A_verification_whose_project_moved_on_before_its_turn_does_not_run()
    {
        var workspace = Verifying(0);
        await File.WriteAllTextAsync(Path.Combine(workspace, "go"), "");
        Edit();

        await Verifier().RunVerificationAsync(Project, CancellationToken.None);

        File.Exists(Path.Combine(workspace, "began")).Should().BeFalse();
        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
    }

    [Fact]
    public void An_older_verification_never_ends_the_one_started_after_it()
    {
        Verifying(0);
        var first = DateTime.UtcNow.AddMinutes(-1);
        Project.VerificationStartedAt = DateTime.UtcNow;

        _projects.TryEndVerification(_id, first, ProjectStatus.Completed).Should().BeFalse();
        Project.Status.Should().Be(ProjectStatus.AwaitingVerification);
        _projects.TryEndVerification(_id, Project.VerificationStartedAt, ProjectStatus.Completed).Should().BeTrue();
        Project.Status.Should().Be(ProjectStatus.Completed);
    }

    [Fact]
    public void Work_that_saw_the_project_before_the_change_does_not_move_it_on()
    {
        _projects.UpdateProjectStatus(_id, ProjectStatus.InProgress);
        Edit();

        _projects.TryMoveStatus(_id, ProjectStatus.InProgress, ProjectStatus.AwaitingVerification).Should().BeFalse();

        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
    }

    [Fact]
    public async Task A_change_made_during_the_analysis_is_analysed_after_it()
    {
        _model.Replies.Enqueue((Planned, "end_turn"));
        _model.OnRequest = Edit;

        await _projects.AnalyzeProjectAsync(_id);

        _said.Should().Contain("right after it");
        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
        Project.Tracking.PendingAreas.Should().BeEmpty();

        // The next analysis, with no change during it, ends as usual
        _model.OnRequest = null;
        _model.Replies.Enqueue((Planned, "end_turn"));
        _projects.UpdateProjectStatus(_id, ProjectStatus.WyrmAssigned);
        await _projects.AnalyzeProjectAsync(_id);
        Project.Status.Should().Be(ProjectStatus.Analyzed);
        Edit();
        _said.Should().Contain("60 seconds", "no analysis is running any more");
    }

    [Fact]
    public async Task A_change_made_during_an_analysis_that_left_an_area_unwritten_gets_a_whole_analysis()
    {
        // An area left pending makes the next analysis finish that area only, on the old breakdown
        var twoAreas = Planned.Replace("\"agentType\":\"python\"}]}]}",
            "\"agentType\":\"python\"}]},{\"name\":\"ui\",\"tasks\":[{\"id\":\"ui-1\",\"name\":\"page\",\"description\":\"Write page.py\",\"agentType\":\"python\"}]}]}");
        Directory.CreateDirectory(Path.Combine(Project.Paths.Output, "tasks", "ui-tasks.md"));
        _model.Replies.Enqueue((twoAreas, "end_turn"));
        await _projects.AnalyzeProjectAsync(_id);
        Project.Tracking.PendingAreas.Should().Equal("ui");

        Project.Tracking.PendingAreas = [];
        _model.Replies.Enqueue((twoAreas, "end_turn"));
        _model.OnRequest = Edit;
        await _projects.AnalyzeProjectAsync(_id);

        Project.Status.Should().Be(ProjectStatus.SpecificationModified);
        Project.Tracking.PendingAreas.Should().BeEmpty();
    }

    private async Task<string> UpdateSpecAsync(string path, bool decisionOpen = false, bool draftUndecided = false)
    {
        var spec = (await ProjectService.LoadSpecificationForAnalysisAsync(Project))!;
        spec.Name = "p";
        spec.FilePath = path;
        spec.Features.Add(new Feature
        {
            Id = "f-1", Name = "Farewell", Description = "Print Bye", Status = FeatureStatus.Ready,
            Decisions = decisionOpen ? [new FeatureDecision { Id = "D1", State = FeatureDecisionState.Proposed }] : []
        });
        if (draftUndecided)
            spec.Features.Add(new Feature { Id = "f-2", Name = "Later", Description = "x", Decisions = [new FeatureDecision { Id = "D1" }] });
        await SpecificationService.PersistFeaturesAsync(spec);
        var tool = new ProcessFeaturesTool(new Dictionary<string, Specification> { ["p"] = spec }, _projects.MarkSpecificationModified);
        return await tool.ExecuteAsync(_dir, new Dictionary<string, object> { ["action"] = "update_spec", ["specification_name"] = "p" });
    }

    [Theory]
    [InlineData(ProjectStatus.Prototype, "not approved yet")]
    [InlineData(ProjectStatus.Failed, "retry_analysis")]
    [InlineData(ProjectStatus.New, "coming analysis")]
    [InlineData(ProjectStatus.WyrmAssigned, "coming analysis")]
    [InlineData(ProjectStatus.Completed, "60 seconds")]
    public async Task Update_spec_says_when_the_project_is_analysed_or_why_not(ProjectStatus status, string says)
    {
        _projects.UpdateProjectStatus(_id, status);

        var reply = await UpdateSpecAsync(SpecPath);

        reply.Should().Contain(says);
        if (status != ProjectStatus.Completed)
        {
            reply.Should().NotContain("60 seconds");
            Project.Status.Should().Be(status);
        }
    }

    [Theory]
    [InlineData(ProjectExecutionState.Paused, "resumed")]
    [InlineData(ProjectExecutionState.Suspended, "resumed")]
    [InlineData(ProjectExecutionState.Cancelled, "cancelled")]
    public async Task Update_spec_of_a_project_not_running_says_so(ProjectExecutionState state, string says)
    {
        _projects.UpdateProjectStatus(_id, ProjectStatus.Analyzed);
        _projects.SetExecutionState(_id, state).Should().BeTrue();

        (await UpdateSpecAsync(SpecPath)).Should().Contain(says).And.NotContain("60 seconds");
    }

    [Fact]
    public async Task Update_spec_says_that_Wyvern_is_off_that_a_decision_is_open_and_that_no_project_is_registered()
    {
        _projects.UpdateProjectStatus(_id, ProjectStatus.Analyzed);
        (await UpdateSpecAsync(SpecPath, draftUndecided: true)).Should().NotContain("has not made yet", "a draft holds nothing up (TASK-381)");
        (await UpdateSpecAsync(SpecPath, decisionOpen: true)).Should().Contain("decisions the person has not made yet");

        await _projects.SetAgentEnabledAsync(_id, "wyvern", false);
        (await UpdateSpecAsync(SpecPath)).Should().Contain("Wyvern is switched off").And.NotContain("60 seconds");

        (await UpdateSpecAsync("")).Should().Contain("No project is registered");
    }

    [Fact]
    public async Task Updating_an_unapproved_specification_says_that_approval_comes_first()
    {
        _projects.UpdateProjectStatus(_id, ProjectStatus.Prototype);
        var tool = new SpecificationManagementTool(new Dictionary<string, Specification>(), _projects.MarkSpecificationModified, projectsPath: _dir);

        var reply = await tool.ExecuteAsync(_dir, new Dictionary<string, object>
        {
            ["action"] = "update", ["name"] = "p", ["content"] = "# p\n\nA script greet.py that prints Hello to everyone."
        });

        reply.Should().Contain("updated successfully").And.Contain("not approved yet").And.NotContain("Wyvern will reprocess");
    }

    [Fact]
    public async Task Approval_stores_the_full_path_of_a_specification_it_finds()
    {
        _projects.UpdateProjectStatus(_id, ProjectStatus.Prototype);
        Project.Paths.Specification = "";
        _repo.Update(Project);

        (await _projects.ApproveProjectAsync(_id)).Should().BeTrue();

        Project.Paths.Specification.Should().Be(Path.GetFullPath(SpecPath));
        (await ProjectService.LoadSpecificationForAnalysisAsync(Project)).Should().NotBeNull();
    }
}
