using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-327 (CR-27): a Kobold's run sent its whole conversation on every model call, so a long run grew until the
/// provider refused it, and that refusal failed the task as a plain bad request. Birko TASK-1105 added the budget
/// (<c>AgentOptions.MaxConversationCharacters</c>, off by default) and the failure kind (<c>ContextWindowExceeded</c>);
/// <see cref="KoboldFactory"/> now sets the budget from the model's context window (<see cref="ConversationBudget"/>), and
/// <see cref="RunOutcomePolicy"/> names the kind in the task's error.
/// </summary>
public class KoboldConversationBudgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_budget_{Guid.NewGuid():N}");

    public KoboldConversationBudgetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private KoboldLairConfiguration Config(int defaultWindow = 131_072, Dictionary<string, int>? windows = null,
        Dictionary<string, string>? providerSettings = null) => new()
    {
        ProjectsPath = _dir,
        DefaultProvider = "ollama",
        Limits = new AgentLimits { DefaultContextWindowTokens = defaultWindow },
        Providers =
        [
            new ProviderConfig
            {
                Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true, RequiresApiKey = false,
                CompatibleAgents = ["all"], Configuration = providerSettings ?? new(),
                ContextWindows = new(windows ?? new(), StringComparer.OrdinalIgnoreCase),
            }
        ]
    };

    /// <summary>The budget a Kobold of agent type <c>coding</c> gets, built the way Drake builds one.</summary>
    private int BudgetOf(KoboldLairConfiguration config)
    {
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        var (type, settings, _) = providers.GetProviderSettingsForKoboldAgentType("coding", _dir);
        var kobold = new KoboldFactory(null, NullLoggerFactory.Instance, config)
            .CreateKobold(type, "coding", new AgentOptions { WorkingDirectory = _dir }, settings);
        return kobold.Agent.Options.MaxConversationCharacters;
    }

    [Fact]
    public void A_Kobold_gets_a_budget_from_its_models_context_window()
    {
        // 32,768 tokens, a quarter kept back for the prompt, tools and reply, three characters a token
        BudgetOf(Config(windows: new() { ["m1"] = 32_768 })).Should().Be((32_768 - 8_192) * 3);
    }

    [Fact]
    public void The_models_own_window_wins_over_its_providers_and_the_providers_over_the_default()
    {
        BudgetOf(Config(windows: new() { ["m1"] = 32_768 }, providerSettings: new() { ["contextWindow"] = "65536" }))
            .Should().Be((32_768 - 8_192) * 3);
        BudgetOf(Config(windows: new() { ["other-model"] = 32_768 }, providerSettings: new() { ["contextWindow"] = "65536" }))
            .Should().Be((65_536 - 16_384) * 3, "another model's window says nothing of this one");
    }

    [Fact]
    public void A_model_with_no_known_window_gets_the_default_and_a_default_of_zero_sends_everything()
    {
        BudgetOf(Config()).Should().Be((131_072 - 16_384) * 3);
        BudgetOf(Config(defaultWindow: 0)).Should().Be(0);
    }

    [Fact]
    public void A_budget_the_caller_set_stands()
    {
        var kobold = new KoboldFactory(null, NullLoggerFactory.Instance, Config())
            .CreateKobold("ollama", "coding", new AgentOptions { WorkingDirectory = _dir, MaxConversationCharacters = 12_345 });

        kobold.Agent.Options.MaxConversationCharacters.Should().Be(12_345);
    }

    /// <summary>Answers each call with the script's next reply and records what it was sent.</summary>
    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public List<List<Message>> Calls { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add([.. messages]);
            return Task.FromResult(script(Calls.Count));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static string FileText(int n) => $"file {n}: " + new string((char)('a' + n), 12_000);

    private static string Json(IEnumerable<Message> messages) => JsonSerializer.Serialize(messages);

    [Fact]
    public async Task A_run_whose_tool_results_outgrow_the_budget_finishes_with_its_first_message_and_whole_results()
    {
        const int Reads = 8; // 8 × 12,000 characters, about twice the budget below
        for (var n = 1; n <= Reads; n++)
            File.WriteAllText(Path.Combine(_dir, $"part{n}.txt"), FileText(n));
        var model = new ScriptedProvider(call => call <= Reads
            ? new LlmResponse
            {
                StopReason = "tool_use",
                Content = [ContentBlock.ToolUse($"read{call}", "read_file", $"{{\"file_path\": \"part{call}.txt\"}}")]
            }
            : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Read them all." }] });
        using var _ = KoboldLairAgentFactory.UseProviders((_, agentType) => agentType == "coding" ? model : null);

        // A 20,000-token window: a budget of (20,000 − 5,000) × 3 = 45,000 characters
        var kobold = new KoboldFactory(null, NullLoggerFactory.Instance, Config())
            .CreateKobold("ollama", "coding", new AgentOptions { WorkingDirectory = _dir, Verbose = false },
                new Dictionary<string, string> { ["model"] = "m1", ["contextWindow"] = "20000" });
        kobold.Agent.Options.MaxConversationCharacters.Should().Be(45_000);
        kobold.AssignTask(Guid.NewGuid(), "[read-1] read every part file", "proj", "# Spec\n\nRead the parts.");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 20);

        kobold.Status.Should().Be(KoboldStatus.Done, kobold.ErrorMessage);
        model.Calls.Should().HaveCount(Reads + 1);
        var first = Json([model.Calls[0][0]]);
        var last = model.Calls[^1];

        Json([last[0]]).Should().Be(first, "the first user message is always sent as it is");
        Json(last).Should().NotContain(FileText(1), "the oldest results are left out once the run is over its budget");
        Json(last).Length.Should().BeLessThanOrEqualTo(45_000);
        Json(last).Should().Contain(JsonSerializer.Serialize(FileText(Reads))[1..^1], "the newest result is sent whole");
        foreach (var sent in model.Calls)
            EveryToolCallHasItsResult(sent);
    }

    // A tool call is never sent without its result: every tool_use id in a sent copy is answered in it.
    private static void EveryToolCallHasItsResult(List<Message> sent)
    {
        var text = Json(sent);
        foreach (var message in sent.Where(m => m.Role == "assistant"))
            foreach (var call in JsonSerializer.SerializeToElement(message.Content).EnumerateArray()
                         .Where(b => b.TryGetProperty("type", out var t) && t.GetString() == "tool_use"))
                text.Should().Contain($"\"tool_use_id\":\"{call.GetProperty("id").GetString()}\"");
    }

    [Fact]
    public async Task A_context_length_failure_is_named_in_the_task_and_never_retried()
    {
        var model = new ScriptedProvider(_ => LlmResponse.Error("prompt is too long: 210000 tokens > 200000 maximum",
            new LlmFailure(LlmFailureKind.ContextWindowExceeded, 400)));
        using var _ = KoboldLairAgentFactory.UseProviders((_, agentType) => agentType == "coding" ? model : null);
        var kobold = new KoboldFactory(null, NullLoggerFactory.Instance, Config())
            .CreateKobold("ollama", "coding", new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        kobold.AssignTask(Guid.NewGuid(), "[big-1] work", "proj", "# Spec");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.Failure!.Kind.Should().Be(LlmFailureKind.ContextWindowExceeded);
        kobold.ErrorMessage.Should().Contain(RunOutcomePolicy.ContextWindowExceededNote)
            .And.Contain("prompt is too long", "the provider's own words stay");

        var tracker = new TaskTracker();
        var task = tracker.AddTask("[big-1] work");
        tracker.SetError(task, kobold.ErrorMessage!, kobold.Failure);
        task.ErrorCategory.Should().Be("Permanent");
        task.NextRetryAt.Should().BeNull();
        FailureRecoveryJob.GaveUpReason(task, 5).Should().NotBeNull("the same request fails the same way");
    }

    [Fact]
    public void Another_bad_request_is_not_called_a_context_overflow()
    {
        RunOutcomePolicy.Decide(Birko.AI.Agents.AgentRunOutcome.LlmFailed, "invalid tool schema", "error", plan: null,
                parked: false, [], new LlmFailure(LlmFailureKind.BadRequest, 400))
            .Error.Should().Be("Error: LLM request failed: invalid tool schema");
    }
}
