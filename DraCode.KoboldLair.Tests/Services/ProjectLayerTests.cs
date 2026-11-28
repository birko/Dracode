using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The lifecycle layer at a project's repository root (TASK-213, FEATURE-078 D4), kept as the lifecycle skills keep it:
/// README.md, AGENTS.md and CHANGELOG.md are seeded once when missing and never overwritten (AGENTS.md's marked
/// conventions block excepted, re-rendered from Wyrm's records); docs/features/ is rendered from the specification's
/// features on every refresh, unless the repository already has its own. What already exists is left as it is.
/// </summary>
public class ProjectLayerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dracode_layer_{Guid.NewGuid():N}");

    public ProjectLayerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private const string Spec = "# Café menu\n\nA small tool that prints a café's menu with prices in EUR.\n\n## Rules\n- Use snake_case.\n";

    private static readonly Feature Ordering = new() { Id = "f-1", Name = "Ordering", Description = "Customers order dishes", Status = FeatureStatus.Ready,
        AcceptanceCriteria = ["An order lists its dishes"] };
    private static readonly Feature Menu = new() { Id = "f-2", Name = "Menu display", Description = "Shows the menu" };

    private static ProjectConventionsDocument Records(params string[] conventions) => ProjectConventions.Merge(new ProjectConventionsDocument(),
        string.Join("\n", conventions), conventions.Select(c => new ProjectRecordDraft { Kind = "convention", Text = c, Source = c }).ToList(), [], DateTime.UtcNow);

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    [Fact]
    public async Task A_new_repository_gets_the_whole_layer_and_reports_what_it_wrote()
    {
        var written = await ProjectLayer.ApplyAsync(_root, "Café menu", Spec, [Ordering, Menu], Records("Use snake_case."), "tasks/");

        written.Should().BeEquivalentTo(["README.md", "AGENTS.md", "CHANGELOG.md", "docs/features/README.md",
            "docs/features/FEATURE-001-ordering/idea.md", "docs/features/FEATURE-002-menu-display/idea.md", "docs/features/.koboldlair"]);
        Read("README.md").Should().Contain("# Café menu").And.Contain("A small tool that prints a café's menu");
        Read("AGENTS.md").Should().Contain("Use snake_case.").And.Contain("<!-- koboldlair:conventions -->").And.Contain("tasks/");
        Read("CHANGELOG.md").Should().Contain("## [Unreleased]");
        Read("docs/features/README.md").Should().Contain("FEATURE-001").And.Contain("Ordering").And.Contain("Menu display");
        Read("docs/features/FEATURE-001-ordering/idea.md").Should().Contain("# Ordering").And.Contain("Customers order dishes")
            .And.Contain("- An order lists its dishes").And.Contain("Do not edit");

        (await ProjectLayer.ApplyAsync(_root, "Café menu", Spec, [Ordering, Menu], Records("Use snake_case."), "tasks/"))
            .Should().BeEmpty("nothing changed, so nothing is written (and nothing to commit)");
    }

    [Fact]
    public async Task Prose_is_seeded_once_and_kept_while_the_features_and_the_conventions_block_follow_the_records()
    {
        await ProjectLayer.ApplyAsync(_root, "Café menu", Spec, [Ordering], Records("Use snake_case."), "tasks/");
        File.WriteAllText(Path.Combine(_root, "README.md"), "# Café menu\n\nWritten by the docs task.\n");
        File.AppendAllText(Path.Combine(_root, "AGENTS.md"), "\nA note a person added.\n");
        var renamed = new Feature { Id = "f-1", Name = "Orders", Description = "Customers order and pay" };

        var written = await ProjectLayer.ApplyAsync(_root, "Café menu", Spec, [renamed, Menu], Records("Use snake_case.", "Prices are integer cents."), "tasks/");

        written.Should().BeEquivalentTo(["AGENTS.md", "docs/features/README.md", "docs/features/FEATURE-001-ordering/idea.md",
            "docs/features/FEATURE-002-menu-display/idea.md", "docs/features/.koboldlair"], "the marker keeps the new feature's number");
        Read("README.md").Should().Be("# Café menu\n\nWritten by the docs task.\n", "a seeded file is the project's from then on");
        Read("AGENTS.md").Should().Contain("Prices are integer cents.").And.Contain("A note a person added.");
        Read("docs/features/FEATURE-001-ordering/idea.md").Should().Contain("# Orders", "the folder keeps its first name");
    }

    [Fact]
    public async Task An_imported_repository_gets_only_what_it_lacks_and_nothing_it_has_is_changed()
    {
        File.WriteAllText(Path.Combine(_root, "README.md"), "# My app\n");
        File.WriteAllText(Path.Combine(_root, "AGENTS.md"), "My own guide, no markers.\n");
        Directory.CreateDirectory(Path.Combine(_root, "docs", "features"));
        File.WriteAllText(Path.Combine(_root, "docs", "features", "README.md"), "My own features index\n");

        var written = await ProjectLayer.ApplyAsync(_root, "My app", Spec, [Ordering], Records("Use snake_case."), planLocation: null);

        written.Should().BeEquivalentTo(["CHANGELOG.md"]);
        Read("README.md").Should().Be("# My app\n");
        Read("AGENTS.md").Should().Be("My own guide, no markers.\n", "a guide without KoboldLair's markers is its owner's alone");
        Read("docs/features/README.md").Should().Be("My own features index\n", "its own features folder is left alone");
        Directory.Exists(Path.Combine(_root, "docs", "features", "FEATURE-001-ordering")).Should().BeFalse();
    }

    [Fact]
    public async Task A_repository_whose_plan_KoboldLair_keeps_elsewhere_is_told_so_without_a_local_path()
    {
        await ProjectLayer.ApplyAsync(_root, "My app", Spec, [], Records(), planLocation: null);

        Read("AGENTS.md").Should().Contain("KoboldLair keeps the plan").And.NotContain(":/").And.NotContain(":\\");
        Read("README.md").Should().Contain("KoboldLair keeps its plan");
    }

    [Fact]
    public async Task A_feature_with_a_decision_ledger_gets_its_decisions_md_with_the_history()
    {
        var at = new DateTime(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc);
        var ordering = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order dishes" };
        FeatureLedger.Add(ordering, "Pay by card", "approve: customers expect it", at);
        FeatureLedger.Add(ordering, "Loyalty points", "defer: not for the launch", at);
        FeatureLedger.Add(ordering, "Gift cards", "remove", at);
        FeatureLedger.Decide(ordering, "D1", "changed", "card and phone", at, newText: "Pay by card or phone");
        FeatureLedger.Decide(ordering, "D2", "deferred", "after the launch", at);

        var written = await ProjectLayer.ApplyAsync(_root, "Café menu", Spec, [ordering, Menu], Records(), "tasks/");

        written.Should().Contain("docs/features/FEATURE-001-ordering/decisions.md")
            .And.NotContain("docs/features/FEATURE-002-menu-display/decisions.md", "a feature with no ledger has no decisions file");
        Read("docs/features/FEATURE-001-ordering/decisions.md").Should()
            .Contain("| D1 | Pay by card or phone | changed | card and phone |")
            .And.Contain("| D2 | Loyalty points | deferred | after the launch |")
            .And.Contain("| D3 | Gift cards | proposed | recommended: remove |")
            .And.Contain("D1: proposed → changed — card and phone (was: Pay by card)")
            .And.Contain("Do not edit");
    }
}
