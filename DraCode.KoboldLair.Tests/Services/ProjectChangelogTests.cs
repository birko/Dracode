using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Merging a feature records it in the project's changelog (TASK-216, FEATURE-078 D12), in the Keep a Changelog format:
/// under "## [Unreleased]", the feature under "### Added" with what was built (its approved and changed decisions, or
/// its done tasks), and its finished fix tasks under "### Fixed". A feature already recorded is not added again.
/// </summary>
public class ProjectChangelogTests
{
    private const string Seeded = "# Changelog\n\nAll notable changes to this project are documented here.\n" +
                                  "The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).\n\n## [Unreleased]\n";

    private static TaskRecord Task(string text, string? featureId, TaskStatus status = TaskStatus.Done, string? fixes = null) =>
        new() { Id = Guid.NewGuid().ToString(), Task = text, FeatureId = featureId, Status = status, FixesTaskId = fixes };

    [Fact]
    public void A_merged_feature_is_added_with_its_done_tasks_and_its_fixes()
    {
        var feature = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order dishes.\nMore detail." };
        var menu = Task("[cli-1] Create the menu module: menu.py holds the dishes", "f-1");
        var tasks = new List<TaskRecord>
        {
            menu,
            Task("[cli-2] Print the receipt. Acceptance criteria: it prints", "f-1"),
            Task("[cli-3] Not finished yet", "f-1", TaskStatus.Working),
            Task("[web-1] Another feature's task", "f-2"),
            Task("[fix-1a2b-c3d4e5] Fix what made task cli-1 (1a2b) fail (acceptance): Export MENU is not declared in menu.py\n\nThe failed task: ...", null, fixes: menu.Id)
        };

        var text = ProjectChangelog.Add(Seeded, feature, tasks);

        text.Should().StartWith(Seeded.TrimEnd('\n'));
        text.Should().Contain("## [Unreleased]\n\n### Added\n\n- **Ordering** (in part): Customers order dishes\n  - Create the menu module: menu.py holds the dishes\n  - Print the receipt\n")
            .And.Contain("### Fixed\n\n- Ordering: Export MENU is not declared in menu.py\n")
            .And.NotContain("Not finished yet").And.NotContain("Another feature");
        text.IndexOf("### Added", StringComparison.Ordinal).Should().BeLessThan(text.IndexOf("### Fixed", StringComparison.Ordinal));
    }

    /// <summary>TASK-405: with no "## " heading the entry went above the Unreleased one, and the next merge added it again.</summary>
    [Theory]
    [InlineData("# Changelog")]
    [InlineData("# Changelog\n\nWhat changed.\n")]
    public void A_changelog_with_no_section_gets_the_heading_and_the_entry_under_it_once(string own)
    {
        var feature = new Feature { Id = "f-1", Name = "Ordering" };
        var tasks = new List<TaskRecord> { Task("[a-1] Order", "f-1") };

        var once = ProjectChangelog.Add(own, feature, tasks);

        once.Should().Be(own.TrimEnd('\n') + "\n\n## [Unreleased]\n\n### Added\n\n- **Ordering**\n  - Order\n");
        ProjectChangelog.Add(once, feature, tasks).Should().Be(once);
    }

    [Theory]
    [InlineData("# Changelog\n\n## [1.0.0]\n\n- First\n")]
    [InlineData("# Changelog\n## [1.0.0]\n\n- First\n")]
    public void A_changelog_with_only_releases_gets_the_heading_above_them(string own)
    {
        ProjectChangelog.Add(own, new Feature { Id = "f-1", Name = "Ordering" }, [Task("[a-1] Order", "f-1")])
            .Should().Be("# Changelog\n\n## [Unreleased]\n\n### Added\n\n- **Ordering**\n  - Order\n\n## [1.0.0]\n\n- First\n");
    }

    [Theory]
    [InlineData(TaskStatus.Failed)]
    [InlineData(TaskStatus.Unassigned)]
    public void A_fix_task_of_the_feature_not_done_leaves_the_feature_whole(TaskStatus status)
    {
        var order = Task("[a-1] Order", "f-1");

        var text = ProjectChangelog.Add(Seeded, new Feature { Id = "f-1", Name = "Ordering" },
            [order, Task("[fix-1a2b-c3d4e5] Tidy what the checks noted", "f-1", status, fixes: order.Id)]);

        text.Should().Contain("- **Ordering**\n").And.NotContain("(in part)");
    }

    [Fact]
    public void A_feature_with_a_decision_ledger_lists_what_was_decided_to_be_built()
    {
        var feature = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order dishes" };
        FeatureLedger.Add(feature, "Pay by card or phone", null, DateTime.UtcNow);
        FeatureLedger.Add(feature, "Loyalty points", null, DateTime.UtcNow);
        FeatureLedger.Decide(feature, "D1", "approved", "yes", DateTime.UtcNow);
        FeatureLedger.Decide(feature, "D2", "deferred", "later", DateTime.UtcNow);

        var text = ProjectChangelog.Add(Seeded, feature, [Task("[cli-1] Create payment.py", "f-1")]);

        text.Should().Contain("- **Ordering**: Customers order dishes\n  - Pay by card or phone\n")
            .And.NotContain("Loyalty points").And.NotContain("Create payment.py");
    }

    [Fact]
    public void A_second_feature_joins_the_same_section_and_one_already_recorded_is_not_added_again()
    {
        var ordering = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order" };
        var menu = new Feature { Id = "f-2", Name = "Menu", Description = "Shows the menu" };
        var once = ProjectChangelog.Add(Seeded, ordering, [Task("[a-1] Order", "f-1")]);

        var twice = ProjectChangelog.Add(once, menu, [Task("[b-1] Show", "f-2")]);

        twice.Should().Contain("### Added\n\n- **Ordering**: Customers order\n  - Order\n- **Menu**: Shows the menu\n  - Show\n");
        System.Text.RegularExpressions.Regex.Matches(twice, "### Added").Count.Should().Be(1);
        ProjectChangelog.Add(twice, ordering, [Task("[a-1] Order", "f-1")]).Should().Be(twice);
    }

    [Fact]
    public void A_feature_merged_part_built_lists_only_its_done_work_and_a_later_merge_rewrites_its_entry()
    {
        var feature = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order dishes" };
        FeatureLedger.Add(feature, "Pay by card or phone", null, DateTime.UtcNow);
        FeatureLedger.Decide(feature, "D1", "approved", "yes", DateTime.UtcNow);
        var menu = Task("[cli-1] Create the menu module", "f-1");
        var payment = Task("[cli-2] Create payment.py", "f-1", TaskStatus.Working);
        var other = new Feature { Id = "f-2", Name = "Menu", Description = "Shows the menu" };
        var first = ProjectChangelog.Add(ProjectChangelog.Add(Seeded, feature, [menu, payment]), other, []);

        first.Should().Contain("- **Ordering** (in part): Customers order dishes\n  - Create the menu module\n- **Menu**")
            .And.NotContain("Pay by card", "what was decided is not claimed while it is not built");

        payment.Status = TaskStatus.Done;
        var second = ProjectChangelog.Add(first, feature, [menu, payment]);

        second.Should().Contain("### Added\n\n- **Ordering**: Customers order dishes\n  - Pay by card or phone\n- **Menu**: Shows the menu\n")
            .And.NotContain("(in part)").And.NotContain("Create the menu module");
    }

    [Fact]
    public void A_long_description_is_cut_to_its_lead()
    {
        var feature = new Feature
        {
            Id = "f-1", Name = "Ordering",
            Description = "End-to-end ordering flow for the CLI: interactively prompt for dishes chosen from a hardcoded menu with fixed euro prices and positive quantities, then print a receipt"
        };

        ProjectChangelog.Add(Seeded, feature, []).Should().Contain("- **Ordering**: End-to-end ordering flow for the CLI\n");
    }

    [Fact]
    public void A_changelog_without_an_unreleased_section_gets_one_above_its_releases_and_a_missing_one_is_made()
    {
        var released = "# Changelog\n\n## [1.0.0] - 2026-01-01\n\n### Added\n\n- First release\n";
        var feature = new Feature { Id = "f-1", Name = "Ordering", Description = "Customers order" };

        var text = ProjectChangelog.Add(released, feature, []);

        text.Should().Be("# Changelog\n\n## [Unreleased]\n\n### Added\n\n- **Ordering**: Customers order\n\n## [1.0.0] - 2026-01-01\n\n### Added\n\n- First release\n");
        ProjectChangelog.Add(null, feature, []).Should().Contain("# Changelog").And.Contain("## [Unreleased]\n\n### Added\n\n- **Ordering**");
    }
}
