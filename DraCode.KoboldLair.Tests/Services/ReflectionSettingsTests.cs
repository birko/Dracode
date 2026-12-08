using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The <c>reflect</c> tool follows <c>KoboldLair:Reflection</c> (TASK-259). Kobold used to build the tool with no
/// configuration, so it always ran on the defaults; now Drake hands each Kobold the server's settings, and the tool
/// escalates by the configured confidence threshold and not at all when reflection escalation is off.
/// </summary>
public class ReflectionSettingsTests : IAsyncLifetime
{
    private string _dir = null!;

    public Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_reflectcfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static KoboldImplementationPlan Plan() =>
        new() { ProjectId = "p", TaskId = "t", Steps = [new ImplementationStep { Index = 1, Title = "s", FilesToCreate = ["never.txt"] }] };

    private static Dictionary<string, object> Reflect(int confidence, string decision = "continue") => new()
    {
        ["progress_percent"] = 10, ["confidence_percent"] = confidence, ["decision"] = decision, ["blockers"] = "hard"
    };

    [Theory]
    [InlineData(50, null, false)]   // the default threshold is 30
    [InlineData(50, 60, true)]      // a configured 60 escalates at 50
    [InlineData(20, 10, false)]     // a configured 10 does not escalate at 20
    public async Task The_configured_confidence_threshold_decides(int confidence, int? threshold, bool escalates)
    {
        var alerts = new List<EscalationAlert>();
        var config = threshold is { } t ? new ReflectionConfiguration { EscalationConfidenceThreshold = t } : null;
        var tool = new ReflectionTool(Plan(), null, null, "p", "t", Guid.NewGuid(), "coding", alerts.Add, config);

        await tool.ExecuteAsync("", Reflect(confidence));

        alerts.Should().HaveCount(escalates ? 1 : 0);
    }

    [Fact]
    public async Task With_reflection_off_nothing_escalates_even_on_request()
    {
        var alerts = new List<EscalationAlert>();
        var tool = new ReflectionTool(Plan(), null, null, "p", "t", Guid.NewGuid(), "coding", alerts.Add,
            new ReflectionConfiguration { Enabled = false });

        await tool.ExecuteAsync("", Reflect(5, "escalate"));

        alerts.Should().BeEmpty();
    }

    /// <summary>Calls <c>reflect</c> once, then ends.</summary>
    private sealed class ReflectingProvider(int confidence) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = new List<ContentBlock>
                    {
                        new() { Type = "tool_use", Id = "r1", Name = "reflect", Input = Reflect(confidence) }
                    }
                }
                : new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = "done" } } });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(60, true, true)]
    [InlineData(null, false, false)]
    [InlineData(60, true, false)]
    public async Task A_Kobolds_reflect_tool_uses_the_settings_it_was_given(int? threshold, bool escalates, bool enhanced)
    {
        var agent = new CodingAgent(new ReflectingProvider(confidence: 50), new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "work the plan");
        kobold.ImplementationPlan = Plan();
        if (threshold is { } t)
            kobold.ReflectionConfig = new ReflectionConfiguration { EscalationConfidenceThreshold = t };
        var alerts = new List<EscalationAlert>();
        kobold.OnEscalation = alerts.Add;

        if (enhanced)
            await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 3);
        else
            await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        alerts.Should().HaveCount(escalates ? 1 : 0);
    }

    [Fact]
    public async Task Drake_hands_each_Kobold_the_servers_reflection_settings()
    {
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        var kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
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
        });
        var settings = new ReflectionConfiguration { EscalationConfidenceThreshold = 55 };
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[t-1] Print hello");
        var drake = new Drake(kobolds, tracker, Path.Combine(_dir, "tasks", "a-tasks.md"), "ollama") { ReflectionConfig = settings };

        var kobold = await drake.SummonKoboldAsync(task, "python");

        kobold!.ReflectionConfig.Should().BeSameAs(settings);
    }
}
