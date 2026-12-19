using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Wyvern's refinement and agent-type answers (TASK-264). Since TASK-204 Wyvern has read-only tools, and both questions
/// ran it for one turn: a model that looked a file up first ended on that tool call, and its answer read as "no JSON"
/// (three times in TASK-027's live runs). Both now run over the overseer's turns and read its last reply.
/// </summary>
public class WyvernLookupAnswerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_wyvern_lookup_{Guid.NewGuid():N}");

    public WyvernLookupAnswerTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in with email.");
        File.WriteAllText(Path.Combine(_dir, "auth.ts"), "export function login() {}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Looks something up for its first <paramref name="lookups"/> turns, then answers.</summary>
    private sealed class LookingUp(int lookups, string answer) : ILlmProvider
    {
        public int Calls { get; private set; }
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Calls <= lookups
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = [new ContentBlock { Type = "tool_use", Id = $"look-{Calls}", Name = "read_file",
                        Input = new Dictionary<string, object> { ["file_path"] = "auth.ts" } }]
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = answer }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private Wyvern WyvernOn(ILlmProvider provider)
    {
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        return new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, options), "scripted",
            new Dictionary<string, string>(), options, _dir);
    }

    private static EscalationAlert Alert() => new() { Id = "e1", Type = EscalationType.NeedsSplit, Summary = "too much" };

    private const string Split = """
        { "action": "split", "reason": "two endpoints", "remaining": "Wire them",
          "subtasks": [ { "title": "Login", "description": "auth.ts login" }, { "title": "Logout", "description": "auth.ts logout" } ] }
        """;

    [Fact]
    public async Task A_refinement_that_looks_a_file_up_first_is_read()
    {
        var provider = new LookingUp(lookups: 1, Split);

        var result = await WyvernOn(provider).RefineTaskAsync("t", "backend", Alert(), [], "[api-1] auth.ts", []);

        result.Action.Should().Be(RefinementAction.Split, "one turn used to end on the lookup and read as no JSON");
        result.Problem.Should().BeNull();
        provider.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_refinement_whose_turns_all_end_on_lookups_changes_nothing()
    {
        var provider = new LookingUp(lookups: 100, Split);

        var result = await WyvernOn(provider).RefineTaskAsync("t", "backend", Alert(), [], "[api-1] auth.ts", []);

        result.Action.Should().Be(RefinementAction.NoChange);
        result.Problem.Should().NotBeNullOrWhiteSpace();
        provider.Calls.Should().Be(WyvernAgent.OverseerTurns);
    }

    [Fact]
    public async Task An_agent_type_chosen_after_a_lookup_is_read()
    {
        var provider = new LookingUp(lookups: 2, """{ "agentType": "python", "reason": "a Python script" }""");

        var choice = await WyvernOn(provider).ChooseAgentTypeAsync("[api-1] auth.py", "not TypeScript", ["typescript"]);

        choice.Should().Be(("python", "a Python script"));
    }

    [Fact]
    public async Task An_agent_type_question_whose_turns_all_end_on_lookups_chooses_none()
    {
        var choice = await WyvernOn(new LookingUp(lookups: 100, "{}")).ChooseAgentTypeAsync("[api-1] auth.py", "x", ["typescript"]);

        choice.Should().BeNull();
    }

    [Fact]
    public void The_log_shows_the_start_of_an_unusable_reply_never_all_of_it()
    {
        Wyvern.Start(null).Should().Contain("ended on a lookup");
        Wyvern.Start("  ").Should().Contain("ended on a lookup");
        Wyvern.Start("I think it should be split.").Should().Be("I think it should be split.");
        var longReply = new string('x', 1000);
        Wyvern.Start(longReply).Should().Be(new string('x', 400) + "…");
        Wyvern.Start(new string('y', 400)).Should().Be(new string('y', 400));
    }

    [Fact]
    public void Both_questions_tell_Wyvern_it_may_look_things_up_first()
    {
        // Through the prompts the provider receives
        var provider = new RecordingProvider();
        var wyvern = WyvernOn(provider);

        wyvern.RefineTaskAsync("t", "backend", Alert(), [], "[api-1] auth.ts", []).GetAwaiter().GetResult();
        wyvern.ChooseAgentTypeAsync("[api-1] auth.ts", "x", ["typescript"]).GetAwaiter().GetResult();

        provider.Prompts.Should().HaveCount(2).And.OnlyContain(p => p.Contains("look things up first with your read-only tools"));
    }

    /// <summary>
    /// TASK-328: the reassignment gets the agent-type guide (what each type is for, the selection rules) with the tried
    /// types left out; it used to get a bare comma list.
    /// </summary>
    [Fact]
    public void The_agent_type_question_carries_the_guide_without_the_tried_types()
    {
        var provider = new RecordingProvider();

        WyvernOn(provider).ChooseAgentTypeAsync("[api-1] auth.py", "not TypeScript", ["typescript"]).GetAwaiter().GetResult();

        var prompt = provider.Prompts.Single();
        prompt.Should().Contain(AgentTypeGuide.Text(exclude: ["typescript"]));
        prompt.Should().NotContain("- **typescript**:");
        prompt.Should().Contain("Already tried, never choose: typescript");
    }

    private sealed class RecordingProvider : ILlmProvider
    {
        public List<string> Prompts { get; } = new();
        public string Name => "recording";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompts.Add(messages[0].GetText());
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "{}" }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
