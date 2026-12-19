using System.Reflection;
using System.Text.RegularExpressions;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Factories;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-304 (CR-36): the agent types a task may be given were typed out by hand in four prompts: Wyrm's pre-analysis
/// system prompt and its user message, the Wyrm delegator's catalogue and Wyvern's system prompt. The lists had
/// already drifted, since Wyrm's user message left out debug, test and refactor. They are now rendered from the
/// registry through <see cref="AgentTypeValidator.PromptGroups"/>. Each test reads the prompt as the model gets it and
/// fails when it names a type the validator does not know, or leaves out one it does.
/// </summary>
public class AgentTypePromptTests
{
    private sealed class RecordingProvider : ILlmProvider
    {
        public List<(string System, List<Message> Messages)> Calls { get; } = [];
        public string Name => "recording";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((systemPrompt, [.. messages]));
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn",
                Content = [new ContentBlock { Type = "text", Text = "{\"AnalysisSummary\": \"A project.\"}" }]
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static readonly HashSet<string> Registered = RegisteredTypes();

    private static HashSet<string> RegisteredTypes()
    {
        AgentRegistration.RegisterAll();
        return AgentFactory.GetRegisteredAgentTypes().Select(t => t.ToLowerInvariant()).ToHashSet();
    }

    private static AgentOptions Options => new() { WorkingDirectory = Path.GetTempPath(), Verbose = false };

    private static string SystemPromptOf(Agent agent) =>
        (string)typeof(Agent).GetProperty("SystemPrompt", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(agent)!;

    /// <summary>The text between a heading and the next heading of the same or a higher level.</summary>
    private static string Section(string prompt, string heading)
    {
        var start = prompt.IndexOf(heading, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"the prompt has the heading '{heading}'");
        var body = prompt[(start + heading.Length)..];
        var next = Regex.Match(body, @"^## ", RegexOptions.Multiline);
        return next.Success ? body[..next.Index] : body;
    }

    /// <summary>Every type a list section names: the comma lists after "- **Group**:" and each "- **type**:" line.</summary>
    private static HashSet<string> TypesListedIn(string section)
    {
        var types = new HashSet<string>();
        foreach (Match line in Regex.Matches(section, @"^- \*\*(?<head>[^*]+)\*\*:(?<rest>.*)$", RegexOptions.Multiline))
        {
            var head = line.Groups["head"].Value.Trim();
            if (head.All(c => char.IsLower(c)))
                types.Add(head);
            else
                foreach (var item in line.Groups["rest"].Value.Split(','))
                    types.Add(Regex.Replace(item, @"\(.*?\)", "").Trim());
        }
        types.Remove("");
        return types;
    }

    [Fact]
    public void The_groups_hold_exactly_the_registered_types()
    {
        var grouped = AgentTypeValidator.PromptGroups.SelectMany(g => g.Types).ToList();
        grouped.Should().OnlyHaveUniqueItems();
        grouped.Should().BeEquivalentTo(Registered);
        AgentTypeValidator.PromptList().Should().Contain("coding (general fallback)");
    }

    [Fact]
    public void Wyrm_pre_analysis_lists_every_registered_type_and_no_other()
    {
        var prompt = SystemPromptOf(new WyrmPreAnalysisAgent(new RecordingProvider(), Options));

        TypesListedIn(Section(prompt, "## VALID Agent Types")).Should().BeEquivalentTo(Registered);
    }

    [Fact]
    public void Wyvern_lists_every_registered_type_and_no_other()
    {
        var prompt = SystemPromptOf(new WyvernAgent(new RecordingProvider(), Options));

        TypesListedIn(Section(prompt, "## VALID agentType Values")).Should().BeEquivalentTo(Registered);
    }

    [Fact]
    public void The_delegator_describes_every_registered_type_and_names_no_other()
    {
        var prompt = SystemPromptOf(new WyrmAgent(new RecordingProvider(), Options));

        TypesListedIn(Section(prompt, "## Available Specialist Agents")).Should().BeEquivalentTo(Registered);
        WyrmAgent.Descriptions.Keys.Should().BeEquivalentTo(Registered, "every type has its description, and only those");

        // The selection rules are prose; each type they send a task to must still exist.
        var routedTo = Regex.Matches(Section(prompt, "## Selection Rules"), @"\*\*(?<t>[a-z]+)\*\*")
            .Select(m => m.Groups["t"].Value).ToHashSet();
        routedTo.Should().NotBeEmpty();
        routedTo.Should().BeSubsetOf(Registered);
    }

    /// <summary>
    /// TASK-313 (CR-1): the delegator's prompt said Drake invokes it and that the chosen Kobold then receives the task.
    /// Its only caller is /wyvern's submit_task, which records the choice as a recommendation and starts no agent.
    /// </summary>
    [Fact]
    public void The_delegator_is_not_told_a_pipeline_position_it_does_not_have()
    {
        var prompt = SystemPromptOf(new WyrmAgent(new RecordingProvider(), Options));

        prompt.Should().NotContain("Drake");
        prompt.Should().NotContain("Kobold receives");
        prompt.Should().Contain("/wyvern").And.Contain("no agent is started");
    }

    [Fact]
    public async Task Wyrms_user_message_does_not_restate_the_list()
    {
        var provider = new RecordingProvider();
        var agent = new WyrmPreAnalysisAgent(provider, Options);

        await agent.AnalyzeSpecificationAsync("# Spec\n\nA to-do app in TypeScript.");

        var userMessage = string.Join("\n", provider.Calls.Single().Messages
            .Where(m => m.Role == "user")
            .Select(m => m.Content is string text ? text : System.Text.Json.JsonSerializer.Serialize(m.Content)));
        userMessage.Should().Contain("RecommendedAgentTypes");
        Regex.IsMatch(userMessage, @"^\s*-\s*\**(Systems|Web|Media|Quality|Other)\**:", RegexOptions.Multiline)
            .Should().BeFalse("the list lives in the system prompt only");
    }
}
