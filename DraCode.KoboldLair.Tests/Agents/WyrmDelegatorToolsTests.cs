using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-281 (CR-1): the Wyrm delegator only chooses an agent type, so it holds <c>select_agent</c> and nothing else.
/// It used to inherit Birko's default tool set, which let the task text a <c>/wyvern</c> caller sent make it write files
/// and run commands in the server's own folder, with no command sandbox set on it.
/// </summary>
public class WyrmDelegatorToolsTests
{
    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static WyrmAgent Delegator() =>
        new(new NoModel(), new AgentOptions { WorkingDirectory = Path.GetTempPath(), Verbose = false });

    [Fact]
    public void The_delegator_holds_select_agent_only()
    {
        Delegator().Tools.Select(t => t.Name).Should().Equal("select_agent");
    }

    [Fact]
    public void The_delegator_holds_no_tool_that_writes_a_file_or_runs_a_command()
    {
        Delegator().Tools.Should().NotContain(t =>
            t is WriteFileTool || t is EditFileTool || t is AppendToFileTool || t is RunCommandTool,
            "a model asked to choose an agent type must not be able to change files or run commands");
    }

    [Fact]
    public void The_delegator_select_agent_is_KoboldLairs()
    {
        Delegator().Tools.Single().Should().BeOfType<SelectAgentTool>();
    }
}
