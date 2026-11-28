using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// Dragon records a feature's decision ledger through <c>manage_feature</c> (TASK-214): a choice proposed with its
/// recommendation, the person's verdict with their reason, saved in the features sidecar; only on a switched-on project.
/// </summary>
public class FeatureLedgerToolTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ledger-tool-" + Guid.NewGuid().ToString("N"));

    public FeatureLedgerToolTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch { /* best effort */ }
    }

    private (FeatureManagementTool Tool, Specification Spec) Setup(bool lifecycleOn)
    {
        var spec = new Specification { Name = "diner", FilePath = Path.Combine(_folder, "specification.md") };
        spec.WithFeatures(f => f.Add(new Feature { Name = "Ordering", Description = "Customers order", SpecificationId = spec.Id }));
        var specs = new Dictionary<string, Specification> { ["diner"] = spec };
        return (new FeatureManagementTool(specs, lifecycleFor: _ => lifecycleOn), spec);
    }

    private static Task<string> Run(FeatureManagementTool tool, params (string Key, object Value)[] args) =>
        tool.ExecuteAsync(".", args.ToDictionary(a => a.Key, a => a.Value));

    [Fact]
    public async Task A_choice_is_proposed_with_a_recommendation_decided_with_the_persons_reason_and_saved()
    {
        var (tool, spec) = Setup(lifecycleOn: true);

        var proposed = await Run(tool, ("action", "add_decision"), ("specification_name", "diner"), ("feature_name", "Ordering"),
            ("decision", "Pay by card"), ("recommendation", "approve: customers expect it"));
        var decided = await Run(tool, ("action", "decide"), ("specification_name", "diner"), ("feature_name", "ordering"),
            ("decision_id", "D1"), ("state", "approved"), ("reason", "the owner wants it"));
        var unreasoned = await Run(tool, ("action", "decide"), ("specification_name", "diner"), ("feature_name", "Ordering"),
            ("decision_id", "D1"), ("state", "removed"));
        var listed = await Run(tool, ("action", "list"), ("specification_name", "diner"));

        proposed.Should().Contain("D1 proposed");
        decided.Should().Contain("approved").And.Contain("the owner wants it");
        unreasoned.Should().StartWith("Error").And.Contain("reason");
        listed.Should().Contain("D1 [approved] Pay by card (the owner wants it)");

        var reloaded = new Specification { Name = "diner", FilePath = spec.FilePath };
        await SpecificationService.LoadFeaturesAsync(reloaded, _folder);
        reloaded.Features.Single().Decisions.Should().ContainSingle()
            .Which.Should().Match<FeatureDecision>(d => d.State == FeatureDecisionState.Approved && d.History.Count == 1);
    }

    [Fact]
    public async Task A_project_without_the_lifecycle_layer_keeps_no_ledger()
    {
        var (tool, spec) = Setup(lifecycleOn: false);

        var reply = await Run(tool, ("action", "add_decision"), ("specification_name", "diner"), ("feature_name", "Ordering"),
            ("decision", "Pay by card"), ("recommendation", "approve"));

        reply.Should().StartWith("Error").And.Contain("lifecycle layer");
        spec.Features.Single().Decisions.Should().BeEmpty();
    }
}
