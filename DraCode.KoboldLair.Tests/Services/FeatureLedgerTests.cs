using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A feature's decision ledger (TASK-214, FEATURE-078 D6): each choice the interview raises is recorded as a proposed
/// decision with Dragon's recommendation, then approved, deferred, changed or removed by the person with a reason, every
/// change kept in its history. Only approved and changed decisions are built; a feature with no decisions is built whole.
/// </summary>
public class FeatureLedgerTests
{
    private static readonly DateTime First = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Choices_are_recorded_as_proposed_with_ids_and_the_person_decides_each_with_a_reason()
    {
        var feature = new Feature { Name = "Ordering" };

        var pay = FeatureLedger.Add(feature, "Pay by card", "approve: customers expect it", First);
        var cash = FeatureLedger.Add(feature, "Pay in cash at the counter", null, First);

        (pay.Id, pay.State, pay.Recommendation, cash.Id).Should().Be(("D1", FeatureDecisionState.Proposed, "approve: customers expect it", "D2"));
        FeatureLedger.Decide(feature, "D1", "approved", "the owner wants it", First.AddMinutes(1)).Should().BeNull();
        FeatureLedger.Decide(feature, "d2", "Deferred", "after the launch", First.AddMinutes(2)).Should().BeNull();

        feature.Decisions.Select(d => (d.Id, d.State, d.Reason)).Should().Equal(
            ("D1", FeatureDecisionState.Approved, "the owner wants it"), ("D2", FeatureDecisionState.Deferred, "after the launch"));
        feature.Decisions[1].History.Should().ContainSingle().Which.Should().BeEquivalentTo(new FeatureDecisionChange
        {
            At = First.AddMinutes(2), From = FeatureDecisionState.Proposed, To = FeatureDecisionState.Deferred, Reason = "after the launch"
        });
    }

    [Fact]
    public void A_decision_is_refused_without_a_reason_an_unknown_state_or_an_unknown_id_and_changed_keeps_the_new_form()
    {
        var feature = new Feature { Name = "Ordering" };
        FeatureLedger.Add(feature, "Pay by card", null, First);

        FeatureLedger.Decide(feature, "D1", "approved", "", First).Should().Contain("reason");
        FeatureLedger.Decide(feature, "D1", "maybe", "why not", First).Should().Contain("approved, deferred, changed or removed");
        FeatureLedger.Decide(feature, "D9", "approved", "yes", First).Should().Contain("D9");
        FeatureLedger.Decide(feature, "D1", "changed", "card and phone payments", First, newText: "Pay by card or phone").Should().BeNull();

        feature.Decisions[0].Text.Should().Be("Pay by card or phone", "a row is rewritten to its current form");
        feature.Decisions[0].History.Should().ContainSingle(h => h.FormerText == "Pay by card");
    }

    [Fact]
    public void Only_approved_and_changed_decisions_are_built_and_a_feature_without_decisions_is_built_whole()
    {
        var feature = new Feature { Name = "Ordering" };
        FeatureLedger.Add(feature, "Pay by card", null, First);
        FeatureLedger.Add(feature, "Pay in cash", null, First);
        FeatureLedger.Add(feature, "Loyalty points", null, First);
        FeatureLedger.Add(feature, "Gift cards", null, First);
        FeatureLedger.Decide(feature, "D1", "approved", "yes", First);
        FeatureLedger.Decide(feature, "D2", "changed", "card terminal only", First, newText: "Pay at the card terminal");
        FeatureLedger.Decide(feature, "D3", "removed", "out of budget", First);

        FeatureLedger.Buildable(feature)!.Select(d => d.Id).Should().Equal("D1", "D2");
        FeatureLedger.Buildable(new Feature { Name = "Menu" }).Should().BeNull("no ledger: the whole feature is built");
    }

    [Fact]
    public void Wyvern_builds_only_the_approved_and_changed_decisions_of_a_switched_on_project()
    {
        var ordering = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order", Priority = "high" };
        FeatureLedger.Add(ordering, "Pay by card", null, First);
        FeatureLedger.Add(ordering, "Loyalty points", null, First);
        FeatureLedger.Decide(ordering, "D1", "approved", "yes", First);
        FeatureLedger.Decide(ordering, "D2", "deferred", "later", First);
        var undecided = new Feature { Id = "f-2", Name = "Reviews", Description = "Customers review dishes" };
        FeatureLedger.Add(undecided, "Star ratings", null, First);
        var whole = new Feature { Id = "f-3", Name = "Menu", Description = "Shows the menu" };

        var on = Wyvern.FeaturesSection([ordering, undecided, whole], lifecycleOn: true);
        var off = Wyvern.FeaturesSection([ordering, undecided, whole], lifecycleOn: false);

        on.Should().Contain("### Ordering").And.Contain("Build only these decisions").And.Contain("- D1: Pay by card")
            .And.Contain("Do NOT build").And.Contain("- D2: Loyalty points (deferred: later)")
            .And.Contain("### Menu").And.NotContain("### Reviews", "nothing of it is decided to be built yet")
            .And.NotContain("Star ratings");
        off.Should().Contain("### Ordering").And.Contain("### Reviews").And.NotContain("Build only these decisions",
            "with the layer off every feature is built whole");
    }
}
