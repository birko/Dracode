using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.SubAgents;
using DraCode.KoboldLair.Agents.Tools;
using FluentAssertions;
using Agent = Birko.AI.Agents.Agent;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-307 (CR-39): Warden held 33 tools under a prompt that said about 20, so every delegation paid for every schema
/// and a wrong pick grew likelier. It is split: Warden keeps the work going on in the projects, Keeper takes how
/// projects and the server are set up. No tool is in both, each prompt names its own tools and none of the other's,
/// and Dragon routes to both.
/// </summary>
public class CouncilSplitTests
{
    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
    }

    private static readonly string[] Operations =
    [
        "agent_status", "project_progress", "view_task_details", "view_analysis", "view_workspace", "retry_analysis",
        "retry_failed_task", "batch_task_operations", "set_task_priority", "cancel_task", "pause_project",
        "resume_project", "suspend_project", "cancel_project", "pending_decisions", "view_notifications",
        "retry_verification", "view_verification_report", "skip_verification",
    ];

    private static readonly string[] Administration =
    [
        "manage_agents", "manage_external_paths", "user_settings", "view_cost_report", "lifecycle_layer",
        "decision_gate", "preview", "reset_project", "delete_project",
    ];

    private static WardenAgent Warden() => new(new NoModel());

    private static KeeperAgent Keeper() => new(new NoModel(), resetProject: (_, _) => Task.FromResult((true, "")));

    /// <summary>
    /// Every tool an agent can hold: those it builds itself, and those its constructor takes (read by name from an
    /// uninitialised instance, since building each needs the server's services).
    /// </summary>
    private static HashSet<string> ToolsOf(Agent agent)
    {
        var names = agent.Tools.Select(t => t.Name).ToHashSet();
        foreach (var parameter in agent.GetType().GetConstructors().Single().GetParameters())
            if (typeof(Tool).IsAssignableFrom(parameter.ParameterType))
                names.Add(((Tool)RuntimeHelpers.GetUninitializedObject(parameter.ParameterType)).Name);
        return names;
    }

    private static string SystemPromptOf(Agent agent) =>
        (string)typeof(Agent).GetProperty("SystemPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(agent)!;

    /// <summary>The tool names a prompt quotes: the backticked snake_case words that are a council tool's name.</summary>
    private static HashSet<string> QuotedTools(string prompt) =>
        Regex.Matches(prompt, "`([a-z_]+)`").Select(m => m.Groups[1].Value)
            .Where(n => Operations.Contains(n) || Administration.Contains(n)).ToHashSet();

    [Fact]
    public void Warden_holds_the_operations_and_Keeper_the_administration_with_no_tool_in_both()
    {
        ToolsOf(Warden()).Should().BeEquivalentTo(Operations);
        ToolsOf(Keeper()).Should().BeEquivalentTo(Administration);
        Operations.Intersect(Administration).Should().BeEmpty();
    }

    [Fact]
    public void Each_prompt_names_its_own_tools_and_none_of_the_others()
    {
        QuotedTools(SystemPromptOf(Warden())).Should().BeEquivalentTo(Operations);
        QuotedTools(SystemPromptOf(Keeper())).Should().BeEquivalentTo(Administration);
        SystemPromptOf(Warden()).Should().NotContain("~20 tools", "the count it gave was wrong, and a list needs none");
    }

    [Fact]
    public async Task Dragon_delegates_to_Keeper_and_names_it_beside_Warden()
    {
        string? member = null;
        var tool = new DelegateToCouncilTool((m, _, _) => { member = m; return Task.FromResult("done"); });

        var reply = await tool.ExecuteAsync("", new Dictionary<string, object> { ["council_member"] = "Keeper", ["task"] = "lower shop's Kobold limit to 2" });

        reply.Should().Be("done");
        member.Should().Be("keeper");
        tool.Description.Should().Contain("Keeper (").And.Contain("delegated to each");
        var dragon = SystemPromptOf(new DragonAgent(new NoModel()));
        dragon.Should().Contain("**Keeper**").And.Contain("Sage / Seeker / Sentinel / Warden / Keeper")
            .And.Contain("delegated twice");
    }
}
