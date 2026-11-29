using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.SubAgents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// What Dragon's reply did, said by code rather than by the model (TASK-234): the tools Dragon and its council ran in a
/// turn are recorded, and the reply carries a receipt (what was changed, what was tried and failed, or that nothing was
/// changed) and the output of the read tools behind it, so the person can always see the source.
/// </summary>
public class TurnReceiptTests
{
    private static TurnLedger.Entry Call(string agent, string tool, string result, params (string Key, object Value)[] input) =>
        new(agent, tool, input.ToDictionary(i => i.Key, i => i.Value), result, result.StartsWith("Error", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void A_turn_that_ran_no_change_says_nothing_was_changed_and_carries_the_reports_it_read()
    {
        var receipt = TurnReceipt.Build([
            Call("Dragon", "delegate_to_council", "Sage says: here is the history", ("council_member", "sage")),
            Call("Sage", "view_specification_history", "| 1 | SpecificationCreated |", ("name", "shop")),
            Call("Sage", "manage_specification", "✅ Loaded specification 'shop'", ("action", "load"), ("name", "shop"))
        ]);

        receipt.Changes.Should().BeEmpty();
        receipt.Failed.Should().BeEmpty();
        receipt.Summary.Should().Be("Nothing was changed.");
        receipt.Sources.Select(s => (s.Agent, s.Tool)).Should().Equal(("Sage", "view_specification_history"), ("Sage", "manage_specification load"));
        receipt.Sources[0].Output.Should().Be("| 1 | SpecificationCreated |");
    }

    [Fact]
    public void A_change_is_named_with_who_made_it_and_its_target_and_a_failed_one_is_kept_apart()
    {
        var receipt = TurnReceipt.Build([
            Call("Sage", "manage_specification", "✅ Specification 'shop' updated", ("action", "update"), ("name", "shop"), ("content", "...")),
            Call("Warden", "pause_project", "Error: project 'tea' not found", ("project", "tea")),
            Call("Sentinel", "git_merge", "## Merging feature/x → main\n\n**Merge successful!**", ("action", "merge"), ("project", "shop"), ("branch", "feature/x"))
        ]);

        receipt.Changes.Should().Equal("Sage: manage_specification update (shop)", "Sentinel: git_merge merge (shop, feature/x)");
        receipt.Failed.Should().Equal("Warden: pause_project (tea)");
        receipt.Summary.Should().Be("Changed: Sage: manage_specification update (shop); Sentinel: git_merge merge (shop, feature/x). Failed: Warden: pause_project (tea).");
    }

    [Fact]
    public void A_long_report_is_cut_and_says_so()
    {
        var receipt = TurnReceipt.Build([Call("Warden", "view_cost_report", new string('x', TurnReceipt.MaxSourceChars + 10), ("action", "summary"))]);

        receipt.Sources.Single().Output.Should().HaveLength(TurnReceipt.MaxSourceChars);
        receipt.Sources.Single().Truncated.Should().BeTrue();
    }

    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
    }

    [Fact]
    public void Every_tool_Dragon_and_its_council_have_is_classified()
    {
        var provider = new NoModel();
        var agents = new Birko.AI.Agents.Agent[]
        {
            new DragonAgent(provider), new SageAgent(provider), new SeekerAgent(provider),
            new SentinelAgent(provider, new GitService(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitService>.Instance)),
            new WardenAgent(provider)
        };

        var unknown = agents.SelectMany(a => a.Tools).Select(t => t.Name).Distinct().Where(n => !TurnReceipt.Knows(n)).ToList();

        unknown.Should().BeEmpty("a tool nobody classified could change something without the receipt saying so");
    }
}
