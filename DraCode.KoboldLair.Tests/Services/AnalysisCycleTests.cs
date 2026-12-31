using System.Collections.Concurrent;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-322: Wyrm's, Wyvern's and the verification cycles awaited every project's work, and a cycle never overlaps the
/// last, so one slow analysis or verification held every other project's, and a re-analysis waited for every first
/// analysis of its cycle. Each cycle now starts each project's work and returns (<see cref="ProjectWork"/>, TASK-290's
/// shape), a project still at work is not started again, and shutdown waits for the work in flight.
/// </summary>
public class AnalysisCycleTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private ProjectService _projects = null!;
    private WyrmFactory _wyrms = null!;
    private WyvernFactory _wyverns = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_analysiscycle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();

        var config = new KoboldLairConfiguration { ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = [new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"], Configuration = [] }] };
        var providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        _wyrms = new WyrmFactory(_repo, providers);
        _wyverns = new WyvernFactory(providers, _repo, config);
        _projects = new ProjectService(_repo, _wyverns,
            NullLogger<ProjectService>.Instance, new GitService(), config);
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<Project> AddProject(string name, ProjectStatus status)
    {
        var folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(folder);
        var specPath = Path.Combine(folder, "specification.md");
        await File.WriteAllTextAsync(specPath, $"# {name}");
        var project = new Project
        {
            Name = name, OwnerId = "o", Status = status, ExecutionState = ProjectExecutionState.Running,
            Agents = { Wyrm = { Enabled = true } },
            Paths = { Specification = specPath, Output = folder }
        };
        await _repo.AddAsync(project);
        await _repo.SetAgentEnabledAsync(project.Id, "wyvern", true);
        return project;
    }

    /// <summary>Records which projects' work started, and holds every project named "slow…" until released.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentQueue<string> Finished { get; } = new();

        public async Task PassAsync(string projectName)
        {
            Started.Enqueue(projectName);
            if (projectName.StartsWith("slow", StringComparison.Ordinal))
                await _released.Task;
            Finished.Enqueue(projectName);
        }

        public void Release() => _released.TrySetResult();

        public int StartedCount(string name) => Started.Count(n => n == name);

        public async Task UntilFinishedAsync(string name)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (!Finished.Contains(name))
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"{name} did not finish");
                await Task.Delay(20);
            }
        }

        public async Task UntilStartedAsync(string name, int count = 1)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (StartedCount(name) < count)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"{name} did not start");
                await Task.Delay(20);
            }
        }
    }

    // --- Wyrm ---

    /// <summary>A model that answers a usable recommendation once the gate lets the project through.</summary>
    private sealed class GatedModel(Gate gate, string projectName) : ILlmProvider
    {
        public string Name => "gated";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            await gate.PassAsync(projectName);
            return new LlmResponse
            {
                StopReason = "end_turn",
                Content = [new ContentBlock { Type = "text", Text = """{ "AnalysisSummary": "An app." }""" }]
            };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class WyrmRunner(WyrmFactory wyrms, ProjectService projects, Gate gate)
        : WyrmProcessingService(NullLogger<WyrmProcessingService>.Instance, projects, wyrms)
    {
        protected override WyrmPreAnalysisAgent CreateAgent(Project project) =>
            new(new GatedModel(gate, project.Name), new Birko.AI.AgentOptions());

        public Task CycleAsync() => ExecuteCycleAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Wyrm_pre_analyses_another_project_while_one_is_held_and_never_starts_the_held_one_twice()
    {
        var gate = new Gate();
        await AddProject("slow-wyrm", ProjectStatus.New);
        var quick = await AddProject("quick-wyrm", ProjectStatus.New);
        var wyrm = new WyrmRunner(_wyrms, _projects, gate);

        await wyrm.CycleAsync().WaitAsync(Wait); // returns while slow-wyrm is held
        await gate.UntilFinishedAsync("quick-wyrm");
        await TaskUntil(() => _projects.GetProject(quick.Id)!.Status == ProjectStatus.WyrmAssigned);

        await wyrm.CycleAsync().WaitAsync(Wait);
        gate.StartedCount("slow-wyrm").Should().Be(1, "a project still being pre-analysed is not started again");

        var stopping = wyrm.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        stopping.IsCompleted.Should().BeFalse("shutdown waits for the pre-analysis in flight");
        gate.Release();
        await stopping.WaitAsync(Wait);
    }

    [Fact]
    public async Task Wyrm_keeps_its_limit_of_five_projects_at_once()
    {
        var gate = new Gate();
        for (var i = 0; i < 7; i++)
            await AddProject($"slow-{i}", ProjectStatus.New);
        var wyrm = new WyrmRunner(_wyrms, _projects, gate);

        await wyrm.CycleAsync().WaitAsync(Wait);
        await TaskUntil(() => gate.Started.Count >= 5);
        await Task.Delay(200);

        gate.Started.Count.Should().Be(5, "MaxConcurrentProjects still holds");
        gate.Release();
        await wyrm.WhenIdleAsync().WaitAsync(Wait);
        gate.Started.Count.Should().Be(7);
    }

    // --- Wyvern ---

    private sealed class WyvernRunner(ProjectService projects, Gate gate)
        : WyvernProcessingService(NullLogger<WyvernProcessingService>.Instance, projects)
    {
        protected override Task AnalyzeProjectAsync(Project project, CancellationToken cancellationToken) => gate.PassAsync(project.Name);
        protected override Task ReanalyzeModifiedProjectAsync(Project project, CancellationToken cancellationToken) => gate.PassAsync(project.Name);
        public Task CycleAsync() => ExecuteCycleAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Wyvern_analyses_and_reanalyses_other_projects_while_one_analysis_is_held()
    {
        var gate = new Gate();
        await AddProject("slow-wyvern", ProjectStatus.WyrmAssigned);
        await AddProject("quick-wyvern", ProjectStatus.WyrmAssigned);
        await AddProject("changed-spec", ProjectStatus.SpecificationModified);
        var wyvern = new WyvernRunner(_projects, gate);

        await wyvern.CycleAsync().WaitAsync(Wait);
        await gate.UntilFinishedAsync("quick-wyvern");
        await gate.UntilFinishedAsync("changed-spec"); // a re-analysis no longer waits for the cycle's first analyses

        await wyvern.CycleAsync().WaitAsync(Wait);
        gate.StartedCount("slow-wyvern").Should().Be(1, "a project still being analysed is not started again");

        var stopping = wyvern.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        stopping.IsCompleted.Should().BeFalse("shutdown waits for the analysis in flight");
        gate.Release();
        await stopping.WaitAsync(Wait);
    }

    // --- The server's stop (TASK-388) ---

    /// <summary>
    /// Answers the scripted replies, then holds each call until it is cancelled: thrown, or as a provider may, an error reply.
    /// </summary>
    private sealed class HeldModel(bool throws, params string[] replies) : ILlmProvider
    {
        private readonly Queue<string> _replies = new(replies);
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "held";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            if (_replies.TryDequeue(out var reply))
                return new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] };
            Held.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (!throws)
            {
            }
            return LlmResponse.Error("the request was cancelled", LlmFailure.Unknown);
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private const string Breakdown = """
        { "projectName": "p", "areas": [ { "name": "cli", "tasks": [ { "id": "cli-1", "name": "greet", "description": "greet.py", "agentType": "python" } ] } ] }
        """;
    private const string Outline = """
        { "projectName": "p", "areas": [ { "name": "cli", "scope": "the script" } ], "requirements": ["greet"] }
        """;
    private const string Area = """
        { "tasks": [ { "id": "cli-1", "name": "greet", "description": "greet.py", "agentType": "python" } ], "requirementsCoverage": {} }
        """;

    private sealed class RealWyvern(ProjectService projects) : WyvernProcessingService(NullLogger<WyvernProcessingService>.Instance, projects)
    {
        public Task CycleAsync(CancellationToken stopping) => ExecuteCycleAsync(stopping);
    }

    [Theory]
    [InlineData(true, ProjectStatus.WyrmAssigned, 0)]
    [InlineData(false, ProjectStatus.WyrmAssigned, 0)]
    [InlineData(true, ProjectStatus.SpecificationModified, 0)]
    [InlineData(true, ProjectStatus.WyrmAssigned, 1)] // the repair of a reply that is not JSON
    [InlineData(true, ProjectStatus.WyrmAssigned, 2)] // in parts: the outline, an area, an area's batch and the uncovered requirements
    [InlineData(true, ProjectStatus.WyrmAssigned, 3)]
    [InlineData(true, ProjectStatus.WyrmAssigned, 4)]
    [InlineData(true, ProjectStatus.WyrmAssigned, 5)]
    [InlineData(true, ProjectStatus.WyrmAssigned, 6)]
    public async Task A_stop_ends_a_running_analysis_and_the_project_is_analysed_after_the_restart(bool throws, ProjectStatus status, int at)
    {
        var project = await AddProject("stopped", status);
        var model = new HeldModel(throws, at switch { 1 => ["{ \"areas\": nothing }"], 3 => [Outline], 4 => [Outline, Area], 5 => ["{ \"areas\": nothing }"], _ => [] });
        ILlmProvider current = at == 6 ? new CutFirst(Outline, model) : model;
        _wyverns.AnalyzerProviderOverride = () => current;
        if (at >= 2)
            (await _projects.AssignWyvernAsync(project.Id)).AnalyzesInParts = true;
        using var stopping = new CancellationTokenSource();
        var wyvern = new RealWyvern(_projects);

        await wyvern.CycleAsync(stopping.Token).WaitAsync(Wait);
        await model.Held.Task.WaitAsync(Wait);
        await stopping.CancelAsync();
        await wyvern.WhenIdleAsync().WaitAsync(Wait);

        var stored = _projects.GetProject(project.Id)!;
        stored.Status.Should().Be(ProjectStatus.WyrmAssigned, "a stop is no failed analysis");
        stored.Tracking.ErrorMessage.Should().BeNull();

        // A new server, its model answering
        _wyverns.AnalyzerProviderOverride = () => new HeldModel(true, Breakdown.Replace("\"areas\"", "\"structure\": { \"architectureNotes\": \"one script\" }, \"areas\""));
        _wyverns.RemoveWyvern(project.Name);
        await new RealWyvern(_projects).CycleAsync(CancellationToken.None).WaitAsync(Wait);
        await TaskUntil(() => _projects.GetProject(project.Id)!.Status == ProjectStatus.Analyzed);
    }

    /// <summary>Answers the outline, cuts the area's whole reply at the output limit, then hands on to the held model.</summary>
    private sealed class CutFirst(string outline, ILlmProvider then) : ILlmProvider
    {
        private int _calls;
        public string Name => "cut";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => ++_calls switch
            {
                1 => Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = outline }] }),
                2 => Task.FromResult(new LlmResponse { StopReason = "max_tokens", Content = [new ContentBlock { Type = "text", Text = "{ \"tasks\": [" }] }),
                _ => then.SendMessageAsync(messages, tools, systemPrompt, cancellationToken)
            };

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_stop_after_the_breakdown_is_read_saves_it()
    {
        var project = await AddProject("nearly", ProjectStatus.WyrmAssigned);
        Directory.CreateDirectory(Path.Combine(project.Paths.Output, "workspace"));
        await File.WriteAllTextAsync(Path.Combine(project.Paths.Output, "workspace", "old.py"), "x = 1"); // so the structure is asked for
        var model = new HeldModel(true, Breakdown);
        _wyverns.AnalyzerProviderOverride = () => model;
        using var stopping = new CancellationTokenSource();
        var wyvern = new RealWyvern(_projects);

        await wyvern.CycleAsync(stopping.Token).WaitAsync(Wait);
        await model.Held.Task.WaitAsync(Wait);
        await stopping.CancelAsync();
        await wyvern.WhenIdleAsync().WaitAsync(Wait);

        _projects.GetProject(project.Id)!.Status.Should().Be(ProjectStatus.Analyzed, "its features are marked planned by then");
        File.Exists(Path.Combine(project.Paths.Output, "tasks", "cli-tasks.md")).Should().BeTrue();
    }

    private sealed class HeldWyrm(WyrmFactory wyrms, ProjectService projects, ILlmProvider model)
        : WyrmProcessingService(NullLogger<WyrmProcessingService>.Instance, projects, wyrms)
    {
        protected override WyrmPreAnalysisAgent CreateAgent(Project project) => new(model, new Birko.AI.AgentOptions());
        public Task CycleAsync(CancellationToken stopping) => ExecuteCycleAsync(stopping);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_ends_a_running_pre_analysis_and_the_project_stays_New(bool throws)
    {
        var project = await AddProject("stopped-wyrm", ProjectStatus.New);
        var model = new HeldModel(throws);
        using var stopping = new CancellationTokenSource();
        var wyrm = new HeldWyrm(_wyrms, _projects, model);

        await wyrm.CycleAsync(stopping.Token).WaitAsync(Wait);
        await model.Held.Task.WaitAsync(Wait);
        await stopping.CancelAsync();
        await wyrm.WhenIdleAsync().WaitAsync(Wait);

        var stored = _projects.GetProject(project.Id)!;
        stored.Status.Should().Be(ProjectStatus.New);
        stored.Tracking.ErrorMessage.Should().BeNull();
    }

    // --- Verification ---

    private sealed class VerificationRunner(ProjectService projects, Gate gate)
        : WyvernVerificationService(NullLogger<WyvernVerificationService>.Instance, projects,
            new ConfigurationBuilder().Build())
    {
        protected internal override Task RunVerificationAsync(Project project, CancellationToken stoppingToken) =>
            gate.PassAsync(project.Name);

        public Task CycleAsync() => ExecuteCycleAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_projects_verification_runs_while_another_projects_is_held()
    {
        var gate = new Gate();
        await AddProject("slow-verify", ProjectStatus.AwaitingVerification);
        await AddProject("quick-verify", ProjectStatus.AwaitingVerification);
        var verification = new VerificationRunner(_projects, gate);

        await verification.CycleAsync().WaitAsync(Wait);
        await gate.UntilFinishedAsync("quick-verify");

        await verification.CycleAsync().WaitAsync(Wait);
        gate.StartedCount("slow-verify").Should().Be(1, "a project still being verified is not started again");
        gate.StartedCount("quick-verify").Should().Be(2, "a project whose verification ended is taken up again");

        gate.Release();
        await verification.WhenIdleAsync().WaitAsync(Wait);
    }

    // --- ProjectWork ---

    [Fact]
    public async Task Project_work_refuses_a_second_start_while_the_first_runs_and_never_throws_when_waited_on()
    {
        var work = new ProjectWork(NullLogger.Instance);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        work.TryStart("p", () => held.Task).Should().BeTrue();
        work.TryStart("p", () => Task.CompletedTask).Should().BeFalse();
        work.IsRunning("p").Should().BeTrue();

        work.TryStart("failing", () => throw new InvalidOperationException("boom")).Should().BeTrue();
        work.TryStart("cancelled", () => Task.FromCanceled(new CancellationToken(true))).Should().BeTrue();

        held.SetResult();
        await work.WhenIdleAsync().WaitAsync(Wait); // the failure and the cancellation end quietly
        work.TryStart("p", () => Task.CompletedTask).Should().BeTrue("its earlier work ended");
    }

    private static async Task TaskUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }
}
