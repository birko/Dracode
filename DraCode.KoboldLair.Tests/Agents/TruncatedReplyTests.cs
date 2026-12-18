using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-295 (CR-26): a reply cut off at the model's output limit ended the run as <c>Truncated</c>. The cut
/// <c>write_file</c> was not run, nothing told the model, and the task's rerun tried the same write. Now the run goes on,
/// told to write in parts; a second cut with no plan step finished since raises NeedsSplit instead of looping.
/// </summary>
public class TruncatedReplyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_cut_{Guid.NewGuid():N}");

    public TruncatedReplyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Answers call N from a script and keeps what each call was sent.</summary>
    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public List<List<Message>> Sent { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            return Task.FromResult(script(Sent.Count));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse ToolUse(string name, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = name, Input = input }]
    };

    /// <summary>A reply cut at the limit, carrying the cut call as Claude's non-streaming parse keeps it.</summary>
    private static LlmResponse Cut(string file) => new()
    {
        StopReason = "max_tokens",
        Content =
        [
            new ContentBlock { Type = "text", Text = "Writing the whole file now." },
            new ContentBlock
            {
                Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "write_file",
                Input = new Dictionary<string, object> { ["file_path"] = file, ["content"] = "the first half of a very lo" }
            }
        ]
    };

    private static LlmResponse Write(string file, string content) =>
        ToolUse("write_file", new Dictionary<string, object> { ["file_path"] = file, ["content"] = content });

    private static LlmResponse Append(string file, string content) =>
        ToolUse("append_to_file", new Dictionary<string, object> { ["file_path"] = file, ["content"] = content });

    private static LlmResponse Complete(int step) =>
        ToolUse("update_plan_step", new Dictionary<string, object> { ["step_index"] = step, ["status"] = "completed" });

    private static readonly LlmResponse Done = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }]
    };

    private (Kobold Kobold, ScriptedProvider Provider, List<EscalationAlert> Alerts) KoboldOn(
        Func<int, LlmResponse> script, params string[] files)
    {
        var provider = new ScriptedProvider(script);
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "write the files");
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            // No files named on the step: a named file would complete it on its first write (TASK-283), before the
            // script's append_to_file
            Steps = files.Select((f, i) => new ImplementationStep { Index = i + 1, Title = "write " + f }).ToList()
        };
        var alerts = new List<EscalationAlert>();
        kobold.OnEscalation = alerts.Add;
        return (kobold, provider, alerts);
    }

    private static bool HasToolUse(Message message) =>
        (message.Content as IEnumerable<ContentBlock> ?? []).Any(b => b.Type == "tool_use");

    [Fact]
    public async Task A_cut_write_is_followed_by_the_write_in_parts_and_the_task_is_done()
    {
        var (kobold, provider, alerts) = KoboldOn(call => call switch
        {
            1 => Cut("big.txt"),
            2 => Write("big.txt", "first part\n"),
            3 => Append("big.txt", "second part\n"),
            4 => Complete(1),
            _ => Done,
        }, "big.txt");

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        File.ReadAllText(Path.Combine(_dir, "big.txt")).Should().Be("first part\nsecond part\n");
        kobold.Status.Should().Be(KoboldStatus.Done);
        alerts.Should().BeEmpty();

        var afterCut = provider.Sent[1];
        afterCut[^1].GetText().Should().Contain(Kobold.TruncationNotice, "the model is told its reply was cut and to write in parts");
        afterCut[^2].Role.Should().Be("assistant");
        HasToolUse(afterCut[^2]).Should().BeFalse("a cut call with no result would have the next model call refused");
        afterCut[^2].GetText().Should().Contain("Writing the whole file now.");
    }

    [Fact]
    public async Task Two_cuts_in_a_row_on_one_step_escalate_needs_split_and_stop()
    {
        var (kobold, provider, alerts) = KoboldOn(_ => Cut("big.txt"), "big.txt");

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        provider.Sent.Should().HaveCount(2, "the second cut with no step finished ends the run instead of looping");
        alerts.Should().ContainSingle().Which.Type.Should().Be(EscalationType.NeedsSplit);
        kobold.ImplementationPlan!.Escalations.Should().ContainSingle("the escalation is recorded on the plan");
        kobold.Status.Should().NotBe(KoboldStatus.Done);
    }

    [Fact]
    public async Task A_cut_after_a_finished_step_is_a_new_cut_not_a_repeat()
    {
        var (kobold, provider, alerts) = KoboldOn(call => call switch
        {
            1 => Cut("a.txt"),
            2 => Write("a.txt", "a"),
            3 => Complete(1),
            4 => Cut("b.txt"),
            5 => Write("b.txt", "b"),
            6 => Complete(2),
            _ => Done,
        }, "a.txt", "b.txt");

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 20);

        alerts.Should().BeEmpty("a step finished between the two cuts");
        kobold.Status.Should().Be(KoboldStatus.Done);
        provider.Sent[4][^1].GetText().Should().Contain(Kobold.TruncationNotice);
    }

    [Fact]
    public async Task The_basic_plan_path_goes_on_after_a_cut_too()
    {
        var (kobold, _, alerts) = KoboldOn(call => call switch
        {
            1 => Cut("big.txt"),
            2 => Write("big.txt", "first part\n"),
            3 => Append("big.txt", "second part\n"),
            4 => Complete(1),
            _ => Done,
        }, "big.txt");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        File.ReadAllText(Path.Combine(_dir, "big.txt")).Should().Be("first part\nsecond part\n");
        kobold.Status.Should().Be(KoboldStatus.Done);
        alerts.Should().BeEmpty();
    }

    [Fact]
    public void A_cut_turn_left_with_nothing_keeps_a_text()
    {
        var conversation = new List<Message>
        {
            new() { Role = "user", Content = "go" },
            new()
            {
                Role = "assistant",
                Content = new List<ContentBlock> { new() { Type = "tool_use", Id = "x", Name = "write_file", Input = new() } }
            }
        };

        var trimmed = Kobold.WithoutCutToolCalls(conversation);

        trimmed.Should().HaveCount(2);
        HasToolUse(trimmed[^1]).Should().BeFalse();
        trimmed[^1].GetText().Should().NotBeNullOrWhiteSpace("a provider refuses an empty assistant turn");
        HasToolUse(conversation[^1]).Should().BeTrue("the run's own conversation is not changed in place");
    }
}
