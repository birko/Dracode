using System.Diagnostics;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.SubAgents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// A tool stops when its run is cancelled (TASK-079), proven, not assumed: Dragon's run calls delegate_to_council, the
/// council member's own run waits on its model, and cancelling Dragon's run stops the member's model call too, so the
/// whole run ends at once instead of running the member to completion.
/// </summary>
public class ToolCancellationTests
{
    private static LlmResponse Delegate(string member, string task) => new()
    {
        StopReason = "tool_use",
        Content = new List<ContentBlock>
        {
            new()
            {
                Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "delegate_to_council",
                Input = new Dictionary<string, object> { ["council_member"] = member, ["task"] = task },
            },
        },
    };

    [Fact]
    public async Task Cancelling_Dragons_run_stops_the_council_members_model_call_at_once()
    {
        var member = new HangingProvider();
        var sentinel = new SentinelAgent(member, new GitService(), new AgentOptions { Verbose = false });
        var dragon = new DragonAgent(new ScriptedProvider(Delegate("sentinel", "list the branches")),
            new AgentOptions { Verbose = false },
            delegateToCouncil: (name, task, ct) => sentinel.ProcessTaskAsync(task, cancellationToken: ct));

        using var cancel = new CancellationTokenSource();
        var run = dragon.RunAsync("what branches are there?", maxIterations: 3, cancel.Token);
        (await member.Started.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the council member's model was called");

        var stopwatch = Stopwatch.StartNew();
        cancel.Cancel();
        var stopped = async () => await run.WaitAsync(TimeSpan.FromSeconds(10));

        await stopped.Should().ThrowAsync<OperationCanceledException>("the run was cancelled, not completed");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "it stops at once instead of waiting the member out");
        member.SawCancellation.Should().BeTrue("the member's model call got the run's token");
    }

    /// <summary>Answers with one scripted response, then ends the turn.</summary>
    private sealed class ScriptedProvider(LlmResponse first) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? first
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "done" }] });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A model call that never answers: it waits until its token is cancelled.</summary>
    private sealed class HangingProvider : ILlmProvider
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SawCancellation { get; private set; }
        public string Name => "hanging";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                SawCancellation = true;
                throw;
            }
            return new LlmResponse { StopReason = "end_turn" };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
