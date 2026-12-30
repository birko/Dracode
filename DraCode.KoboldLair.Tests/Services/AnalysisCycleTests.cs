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

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_analysiscycle_{Guid.NewGuid():N}");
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
        protected override Task AnalyzeProjectAsync(Project project) => gate.PassAsync(project.Name);
        protected override Task ReanalyzeModifiedProjectAsync(Project project) => gate.PassAsync(project.Name);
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
