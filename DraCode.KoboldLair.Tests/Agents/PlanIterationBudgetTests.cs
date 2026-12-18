using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-302: a plan run was allowed <c>min(max / steps + 2, MaxIterationsPerStep) × steps</c> turns, and
/// <c>MaxIterationsPerStep</c> was Birko's default 10 with no KoboldLair setting: a one-step plan had 10 turns and a
/// two-step plan 20, <c>reflect</c> and <c>update_plan_step</c> included, whatever <c>MaxKoboldIterations</c> (100) said.
/// A plan run now gets the configured maximum, or <c>Planning:IterationsPerStep</c> turns a step for a longer plan.
/// </summary>
public class PlanIterationBudgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_budget_{Guid.NewGuid():N}");

    public PlanIterationBudgetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 100)]
    [InlineData(10, 100)]
    [InlineData(20, 200)]
    [InlineData(0, 100)]
    public void A_plan_run_gets_the_configured_maximum_or_its_steps_allowance(int steps, int budget)
    {
        Kobold.PlanIterationBudget(maxIterations: 100, steps, perStep: 10).Should().Be(budget);
    }

    [Fact]
    public void The_factory_gives_each_Kobold_the_configured_turns_a_step_without_changing_the_shared_options()
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Planning = new PlanningConfiguration { IterationsPerStep = 7 },
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" },
                    Configuration = new()
                }
            }
        };
        var shared = new AgentOptions { WorkingDirectory = _dir, MaxIterationsPerStep = 10 };
        var kobolds = new KoboldFactory(new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db")),
            NullLoggerFactory.Instance, config, defaultOptions: shared);

        var kobold = kobolds.CreateKobold("ollama", "coding");

        kobold.Agent.Options.MaxIterationsPerStep.Should().Be(7);
        shared.MaxIterationsPerStep.Should().Be(10, "the options every Kobold starts from are not changed");
    }

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public int Calls { get; private set; }
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(script(++Calls));

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class LookTool : Tool
    {
        public override string Name => "look";
        public override string Description => "test tool";
        public override object? InputSchema => new { type = "object" };

        // Nothing cancellable: it only answers
        public override Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default) => Task.FromResult("seen");
    }

    private static LlmResponse ToolUse(string name, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = name, Input = input }]
    };

    /// <summary>Fourteen turns of work on a one-step plan, then the step marked done; the run allowed 30 turns.</summary>
    private async Task<(Kobold Kobold, ScriptedProvider Provider)> OneStepNeedingFifteenTurns(bool enhanced)
    {
        var provider = new ScriptedProvider(call => call switch
        {
            <= 14 => ToolUse("look", new Dictionary<string, object>()),
            15 => ToolUse("update_plan_step", new Dictionary<string, object> { ["step_index"] = 1, ["status"] = "completed" }),
            _ => new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }] },
        });
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false, MaxIterationsPerStep = 10 });
        agent.AddTool(new LookTool());
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "investigate the slow query");
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            Steps = [new ImplementationStep { Index = 1, Title = "find the slow query" }]
        };

        if (enhanced)
            await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 30);
        else
            await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 30);
        return (kobold, provider);
    }

    [Fact]
    public async Task A_one_step_plan_may_take_more_than_ten_turns_when_more_are_configured()
    {
        var (kobold, provider) = await OneStepNeedingFifteenTurns(enhanced: true);

        provider.Calls.Should().Be(15, "the run ends when its last step is marked done");
        kobold.Status.Should().Be(KoboldStatus.Done, "the configured 30 turns cover a step that needs 15");
    }

    [Fact]
    public async Task The_basic_plan_path_allows_the_same()
    {
        var (kobold, _) = await OneStepNeedingFifteenTurns(enhanced: false);

        kobold.Status.Should().Be(KoboldStatus.Done, "the configured 30 turns cover a step that needs 15");
    }
}
