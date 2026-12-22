using System.Text.RegularExpressions;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-300: Kobolds of a project with external paths were told to "use the ask_user tool to confirm the location with
/// the user", and held Birko's default <c>ask_user</c>, which on the server always answers with an error, so the
/// confirmation never happened and the model decided alone. A Kobold now holds neither <c>ask_user</c> nor
/// <c>display_text</c>, the note names <c>ask_human</c> on runs that offer it, and no prompt names a tool the model is
/// not offered.
/// </summary>
public class KoboldToolNamesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_toolnames_{Guid.NewGuid():N}");

    public KoboldToolNamesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Records every call: its system prompt, messages and the tools it offered.</summary>
    private sealed class RecordingProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        public List<(string System, List<Message> Messages, List<string> Tools)> Calls { get; } = [];
        public string Name => "recording";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((systemPrompt, [.. messages], tools.Select(t => t.Name).ToList()));
            return Task.FromResult(script(Calls.Count));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Every tool name a Kobold's prompt could mention: Birko's default set and KoboldLair's run tools.</summary>
    private static readonly HashSet<string> KnownToolNames = BirkoDefaultToolNames()
        .Concat(["update_plan_step", "reflect", "modify_plan", "ask_human", "create_implementation_plan"])
        .ToHashSet();

    private static IEnumerable<string> BirkoDefaultToolNames() =>
        new CodingAgent(new RecordingProvider(_ => throw new NotSupportedException()),
            new AgentOptions { WorkingDirectory = Path.GetTempPath(), Verbose = false }).Tools.Select(t => t.Name);

    private static LlmResponse Complete(int step) => new()
    {
        StopReason = "tool_use",
        Content =
        [
            new ContentBlock
            {
                Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "update_plan_step",
                Input = new Dictionary<string, object> { ["step_index"] = step, ["status"] = "completed" }
            }
        ]
    };

    private static readonly LlmResponse Done = new()
    {
        StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "Done." }]
    };

    private (Kobold Kobold, RecordingProvider Provider) KoboldWith(string specificationContext, bool withPlan)
    {
        var provider = new RecordingProvider(call => withPlan && call == 1 ? Complete(1) : Done);
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "[cli-1] add the export command", "proj", specificationContext);
        kobold.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(true, "d1", null));
        if (withPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                ProjectId = "proj",
                Steps = [new ImplementationStep { Index = 1, Title = "add the command" }]
            };
        return (kobold, provider);
    }

    private static string Context(bool canAskHuman) =>
        "# Spec\n\nExport tasks as CSV.\n\n## External Referenced Projects\n\n" + Drake.ExternalLocationNote(canAskHuman);

    private static void EveryNamedToolIsOffered(RecordingProvider provider)
    {
        provider.Calls.Should().NotBeEmpty();
        foreach (var (system, messages, tools) in provider.Calls)
        {
            var text = system + "\n" + string.Join("\n", messages.Select(m => m.GetText()));
            var named = Regex.Matches(text, @"\b[a-z]+(?:_[a-z]+)+\b").Select(m => m.Value)
                .Where(KnownToolNames.Contains).Distinct();
            named.Should().BeSubsetOf(tools, "a prompt must not name a tool the model is not offered");
        }
    }

    [Fact]
    public void A_Kobold_holds_neither_ask_user_nor_display_text()
    {
        var (kobold, _) = KoboldWith(Context(canAskHuman: false), withPlan: false);

        kobold.Agent.Tools.Select(t => t.Name).Should().NotContain(["ask_user", "display_text"],
            "no person reads a Kobold's console on the server");
    }

    // TASK-332: Drake writes the ask-human note before planning. A task whose planning gave no plan runs without one
    // (Drake's StartWorkingAsync, or a plan run's own fallback), holding no ask_human, and its prompt named it.
    public enum Without { PlanlessRun, PlanRunWithNoPlan, PlanRunNotWiredToAsk }

    [Theory]
    [InlineData(Without.PlanlessRun)]
    [InlineData(Without.PlanRunWithNoPlan)]
    [InlineData(Without.PlanRunNotWiredToAsk)]
    public async Task A_run_without_ask_human_is_told_the_note_without_it_and_names_only_tools_it_holds(Without run)
    {
        var (kobold, provider) = KoboldWith(Context(canAskHuman: true), withPlan: run == Without.PlanRunNotWiredToAsk);
        if (run == Without.PlanRunNotWiredToAsk)
            kobold.OnAskHuman = null;

        if (run == Without.PlanlessRun) await kobold.StartWorkingAsync(maxIterations: 3);
        else await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 4);

        EveryNamedToolIsOffered(provider);
        provider.Calls[0].Messages.Should().Contain(m => m.GetText().Contains(Drake.ExternalLocationNote(canAskHuman: false)),
            "the run is told not to create a new location, as no one can confirm it");
    }

    [Fact]
    public async Task A_plan_run_names_only_tools_it_holds_and_is_told_to_ask_with_ask_human()
    {
        var (kobold, provider) = KoboldWith(Context(canAskHuman: true), withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 4);

        EveryNamedToolIsOffered(provider);
        provider.Calls[0].Messages.Should().Contain(m => m.GetText().Contains("ask_human tool to confirm"));
    }

    [Fact]
    public void The_note_names_ask_human_only_when_the_run_can_ask()
    {
        Drake.ExternalLocationNote(canAskHuman: true).Should().Contain("ask_human");
        Drake.ExternalLocationNote(canAskHuman: false).Should().NotContainAny("ask_human", "ask_user");
    }
}
