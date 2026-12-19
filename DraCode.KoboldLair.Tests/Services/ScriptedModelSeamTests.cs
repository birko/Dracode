using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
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
using Microsoft.Extensions.Options;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-324: every agent KoboldLair runs is built from a provider name by <c>KoboldLairAgentFactory</c>, so no test could
/// run a Kobold or the planner on a scripted model through the factories that build them, and the
/// callers of TASK-284's fix went untested (TASK-298's, in the Wyrm delegator, was retired by TASK-328). <c>KoboldLairAgentFactory.UseProviders</c> now hands a test's
/// providers in, for its own async flow only. The gap it closes is below.
/// </summary>
public class ScriptedModelSeamTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private string _dir = null!;
    private SqlProjectRepository _repo = null!;
    private KoboldLairConfiguration _config = null!;
    private ProviderConfigurationService _providers = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_seam_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _repo.InitializeAsync();
        _config = new KoboldLairConfiguration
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
        _providers = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance, Options.Create(_config), Path.Combine(_dir, "user-settings.json"));
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>Answers each call with the script's next reply; counts the calls.</summary>
    private sealed class ScriptedProvider(Func<int, Task<LlmResponse>> script) : ILlmProvider
    {
        private int _calls;
        public int Calls => _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => script(Interlocked.Increment(ref _calls));

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // --- TASK-284's gap: Drake fails the task when its planner gives no plan ---

    [Fact]
    public async Task A_task_whose_planner_model_call_fails_is_failed_with_the_failure_and_no_Kobold_works_on_it()
    {
        var rateLimited = LlmFailure.FromStatusCode(429, TimeSpan.FromSeconds(30));
        var planner = new ScriptedProvider(_ => Task.FromResult(LlmResponse.Error("429 Too Many Requests", rateLimited)));
        var worker = new ScriptedProvider(_ => throw new InvalidOperationException("the Kobold must not run"));
        using var _ = KoboldLairAgentFactory.UseProviders((_, agentType) =>
            agentType == "kobold-planner" ? planner : worker);

        var specPath = Path.Combine(_dir, "p", "specification.md");
        Directory.CreateDirectory(Path.GetDirectoryName(specPath)!);
        await File.WriteAllTextAsync(specPath, "# p");
        var taskFile = Path.Combine(_dir, "p", "tasks", "api-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(taskFile)!);
        var tracker = new TaskTracker();
        tracker.AddTask("[api-1] build the users endpoint");
        tracker.SaveToFile(taskFile);
        var project = new Project
        {
            Name = "p", OwnerId = "o", Status = ProjectStatus.InProgress, ExecutionState = ProjectExecutionState.Running,
            Paths = { Specification = specPath, Output = Path.Combine(_dir, "p"), TaskFiles = { ["api"] = taskFile } }
        };
        await _repo.AddAsync(project);

        var drakes = new DrakeFactory(new KoboldFactory(_repo, NullLoggerFactory.Instance, _config), _providers, _config,
            NullLoggerFactory.Instance, projectRepository: _repo);
        var drake = drakes.CreateDrake(taskFilePath: taskFile, drakeName: "p:api", specificationPath: specPath, projectId: project.Id);
        drake.PlanningEnabled.Should().BeTrue("the planner is what this test drives");
        var task = drake.GetAllTasks().Single();

        await drake.ExecuteTaskAsync(task, "coding").WaitAsync(Wait);

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().StartWith("Planning failed").And.Contain("429");
        task.ErrorCategory.Should().NotBeNullOrEmpty("the provider's classification is kept for failure recovery");
        planner.Calls.Should().Be(1);
        worker.Calls.Should().Be(0, "a task the planner could not plan does not run");
        drakes.RemoveAllDrakesForProject(project.Id);
    }

    private static readonly LlmResponse Done = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Selected." }]
    };

    [Fact]
    public void A_Kobold_built_by_its_factory_gets_the_scripted_model()
    {
        var model = new ScriptedProvider(_ => Task.FromResult(Done));
        using var _ = KoboldLairAgentFactory.UseProviders((_, agentType) => agentType == "coding" ? model : null);

        var kobold = new KoboldFactory(_repo, NullLoggerFactory.Instance, _config).CreateKobold("ollama", "coding");

        kobold.Agent.Provider.Should().BeSameAs(model, "a Kobold is built on the untracked path without a limiter or tracker");
    }

    [Fact]
    public void Without_the_scope_a_provider_name_builds_its_own_provider()
    {
        using (KoboldLairAgentFactory.UseProviders((_, _) => new ScriptedProvider(_ => Task.FromResult(Done)))) { }

        KoboldLairAgentFactory.CreateLlmProvider("ollama", new Dictionary<string, string>(), "coding")
            .Should().NotBeOfType<ScriptedProvider>("a disposed scope hands nothing in");
    }
}
