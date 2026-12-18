using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-298 (CR-29): <c>select_agent</c> kept its result in one static dictionary, and <c>WyrmRunner</c> cleared it, ran
/// the delegator and read it back as three separate steps. Two tasks sent over <c>/wyvern</c> at once could read each
/// other's agent type, or find it cleared. A selection now goes to the run that opened the current
/// <see cref="SelectAgentTool.Capture"/>.
/// </summary>
public class SelectAgentCaptureTests
{
    /// <summary>Answers each model call from a script, which may wait before answering.</summary>
    private sealed class ScriptedProvider(params Func<Task<LlmResponse>>[] turns) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => turns[Math.Min(_calls++, turns.Length - 1)]();

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Select(string agentType) => new()
    {
        StopReason = "tool_use",
        Content =
        [
            new ContentBlock
            {
                Type = "tool_use", Id = "sel-" + agentType, Name = "select_agent",
                Input = new Dictionary<string, object>
                {
                    ["agent_type"] = agentType,
                    ["reasoning"] = "because " + agentType,
                    ["task"] = "task for " + agentType
                }
            }
        ]
    };

    private static LlmResponse Done() =>
        new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Selected." }] };

    private static WyrmAgent Delegator(ILlmProvider provider) =>
        new(provider, new AgentOptions { WorkingDirectory = Path.GetTempPath(), Verbose = false });

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<SelectAgentTool.SelectionCapture> RunDelegator(ILlmProvider provider) => Task.Run(async () =>
    {
        using var capture = SelectAgentTool.Capture();
        await Delegator(provider).RunAsync("Choose an agent", maxIterations: 4);
        return capture;
    });

    [Fact]
    public async Task Two_delegators_running_at_once_each_get_their_own_selection()
    {
        // A selects, then B selects, and only then does A's run end and read its result: the order in which one
        // process-wide result handed A the type B chose.
        var aSelected = Signal();
        var bSelected = Signal();

        var a = new ScriptedProvider(
            () => Task.FromResult(Select("csharp")),
            async () => { aSelected.SetResult(); await bSelected.Task; return Done(); });
        var b = new ScriptedProvider(
            async () => { await aSelected.Task; return Select("react"); },
            () => { bSelected.SetResult(); return Task.FromResult(Done()); });

        var runA = RunDelegator(a);
        var runB = RunDelegator(b);
        var results = await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(30));

        results[0].AgentType.Should().Be("csharp");
        results[0].Reasoning.Should().Be("because csharp");
        results[0].DelegatedTask.Should().Be("task for csharp");
        results[1].AgentType.Should().Be("react");
        results[1].DelegatedTask.Should().Be("task for react");
    }

    [Fact]
    public async Task A_run_that_selects_nothing_reads_no_selection_while_another_run_selects()
    {
        var otherSelected = Signal();
        var quiet = new ScriptedProvider(async () => { await otherSelected.Task; return Done(); });
        var selecting = new ScriptedProvider(
            () => Task.FromResult(Select("python")),
            () => { otherSelected.SetResult(); return Task.FromResult(Done()); });

        var runQuiet = RunDelegator(quiet);
        var runSelecting = RunDelegator(selecting);
        var results = await Task.WhenAll(runQuiet, runSelecting).WaitAsync(TimeSpan.FromSeconds(30));

        results[0].AgentType.Should().BeNull("a delegator that chose nothing has no selection, whatever another chose");
        results[1].AgentType.Should().Be("python");
    }

    [Fact]
    public async Task A_nested_capture_takes_the_selection_and_the_outer_one_is_current_again_after_it()
    {
        var tool = new SelectAgentTool("scripted", null);
        var args = new Dictionary<string, object> { ["agent_type"] = "css", ["reasoning"] = "r", ["task"] = "t" };

        using var outer = SelectAgentTool.Capture();
        using (var inner = SelectAgentTool.Capture())
        {
            await tool.ExecuteAsync(Path.GetTempPath(), args);
            inner.AgentType.Should().Be("css");
        }
        outer.AgentType.Should().BeNull();

        args["agent_type"] = "html";
        await tool.ExecuteAsync(Path.GetTempPath(), args);
        outer.AgentType.Should().Be("html", "disposing the inner capture makes the outer one current again");
    }
}
