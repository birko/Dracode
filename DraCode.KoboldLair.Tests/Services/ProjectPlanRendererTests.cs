using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A project's plan rendered in the standard lifecycle layout (TASK-212, FEATURE-078 D2, D3, D31): the project as an epic,
/// each feature as a story (tasks with no feature in "Other work"), each task as a TASK-NNN file with its state,
/// priority, dependencies, acceptance criteria and a human test plan, in the project's tasks/ folder beside the per-area
/// lists. Numbers are fixed the first time and kept in an id file; the rendering is one-way and never read back.
/// </summary>
public class ProjectPlanRendererTests : IDisposable
{
    private readonly string _project = Path.Combine(Path.GetTempPath(), $"dracode_plan_{Guid.NewGuid():N}", "menu");
    private string Tasks => Path.Combine(_project, "tasks");

    public ProjectPlanRendererTests() => Directory.CreateDirectory(Tasks);

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_project)!, recursive: true); } catch { }
    }

    private static readonly Feature Ordering = new() { Id = "f-1", Name = "Ordering", Description = "Customers order dishes", Status = FeatureStatus.Ready };
    private static readonly Feature Menu = new() { Id = "f-2", Name = "Menu display", Description = "Shows the menu" };

    private static TaskRecord Task(string text, TaskStatus status, string? feature = null, TaskPriority priority = TaskPriority.Normal,
        List<string>? deps = null) =>
        new() { Task = text, Status = status, FeatureId = feature, Priority = priority, Dependencies = deps ?? new(), AssignedAgent = "python" };

    private List<(string Area, TaskRecord Task)> Plan() =>
    [
        ("backend", Task("[api-1] Build the order store. Acceptance criteria: orders persist; an order has dishes", TaskStatus.Done, "f-1", TaskPriority.High)),
        ("backend", Task("[api-2] Take orders (depends on: api-1)", TaskStatus.Verify, "f-1", deps: ["api-1"])),
        ("frontend", Task("[ui-1] Show the menu", TaskStatus.BlockedByFailure, "f-2")),
        ("docs", Task("[doc-1] Write the README", TaskStatus.Unassigned)),
    ];

    private string Read(string relative) => File.ReadAllText(Path.Combine(Tasks, relative));

    [Fact]
    public async Task The_project_is_an_epic_each_feature_a_story_and_each_task_a_file_with_what_it_records()
    {
        var plan = Plan();
        File.WriteAllText(Path.Combine(Tasks, "backend-tasks.md"), "the per-area list Drake works from");

        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [Ordering, Menu], plan);

        var epic = Directory.GetDirectories(Tasks, "EPIC-001-*").Should().ContainSingle().Subject;
        Path.GetFileName(epic).Should().Be("EPIC-001-menu");
        Read("EPIC-001-menu/EPIC.md").Should().Contain("id: EPIC-001").And.Contain("# Menu").And.Contain("in progress")
            .And.Contain("Do not edit").And.Contain("STORY-001").And.Contain("STORY-003");
        Read("EPIC-001-menu/STORY-001-ordering/STORY.md").Should().Contain("id: STORY-001").And.Contain("parent: EPIC-001")
            .And.Contain("# Ordering").And.Contain("Customers order dishes").And.Contain("TASK-001").And.Contain("TASK-002");
        Directory.Exists(Path.Combine(epic, "STORY-002-menu-display")).Should().BeTrue();
        Directory.Exists(Path.Combine(epic, "STORY-003-other-work")).Should().BeTrue("tasks with no feature");

        var first = Read("EPIC-001-menu/STORY-001-ordering/TASK-001-build-the-order-store.md");
        first.Should().Contain("id: TASK-001").And.Contain("parent: STORY-001").And.Contain("status: done")
            .And.Contain("priority: High").And.Contain("tag: api-1").And.Contain("area: backend")
            .And.Contain("- orders persist").And.Contain("- an order has dishes")
            .And.Contain("## Human test plan").And.Contain("Not written yet")
            .And.Contain("Do not edit");
        var second = Read("EPIC-001-menu/STORY-001-ordering/TASK-002-take-orders.md");
        second.Should().Contain("status: verify").And.Contain("depends-on: [TASK-001]").And.Contain("Not recorded");
        Read("EPIC-001-menu/STORY-002-menu-display/TASK-003-show-the-menu.md").Should().Contain("status: to do")
            .And.Contain("blocked: blocked by a failed task");
        Read("README.md").Should().Contain("TASK-002").And.Contain("verify").And.Contain("EPIC-001");
        Read("backend-tasks.md").Should().Be("the per-area list Drake works from", "the per-area lists stay as they are");
    }

    [Fact]
    public async Task Numbers_and_file_names_are_fixed_the_first_time_and_new_work_gets_the_next()
    {
        var plan = Plan();
        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [Ordering, Menu], plan);
        var renamed = new Feature { Id = "f-1", Name = "Orders and payments", Description = "Customers order and pay" };
        plan[0].Task.Task = "[api-1] Build the order and payment store";
        plan.Add(("backend", Task("[api-3] Pay for an order", TaskStatus.Unassigned, "f-1")));

        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [renamed, Menu], plan);

        var story = Path.Combine(Tasks, "EPIC-001-menu", "STORY-001-ordering");
        Directory.GetFiles(story, "TASK-*.md").Select(Path.GetFileName).Should().BeEquivalentTo(
            "TASK-001-build-the-order-store.md", "TASK-002-take-orders.md", "TASK-005-pay-for-an-order.md");
        Read("EPIC-001-menu/STORY-001-ordering/STORY.md").Should().Contain("# Orders and payments");
        Read("EPIC-001-menu/STORY-001-ordering/TASK-001-build-the-order-store.md").Should().Contain("Build the order and payment store");
    }

    [Fact]
    public async Task A_file_left_in_the_rendered_folders_is_removed_and_nothing_outside_them_is_touched()
    {
        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [Ordering, Menu], Plan());
        var stray = Path.Combine(Tasks, "EPIC-001-menu", "STORY-001-ordering", "TASK-099-hand-written.md");
        File.WriteAllText(stray, "edited by hand");
        var mine = Path.Combine(Tasks, "notes.md");
        File.WriteAllText(mine, "a person's own notes");

        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [Ordering, Menu], Plan());

        File.Exists(stray).Should().BeFalse("the plan is a rendering: hand edits are not kept (D3)");
        File.ReadAllText(mine).Should().Be("a person's own notes");
    }

    [Fact]
    public async Task A_task_carries_the_human_test_plan_and_the_description_Wyvern_wrote_for_it()
    {
        // TASK-238 (FEATURE-078 D2, found at its review): every rendered task read "Not written yet." under its human test
        // plan, and its context was only its name, as the tracked text holds no more
        File.WriteAllText(Path.Combine(_project, "analysis.json"), """
            { "areas": [ { "name": "backend", "tasks": [
              { "id": "api-2", "name": "Take orders",
                "description": "Accept an order of dishes over the CLI. Acceptance: an order lists its dishes; an empty order is refused",
                "humanTestPlan": ["Run the CLI and order two dishes: the receipt lists both", "Order nothing: the CLI refuses with a message"] } ] } ] }
            """);

        await ProjectPlanRenderer.RenderAsync(_project, "Menu", [Ordering, Menu], Plan());

        var takeOrders = Read("EPIC-001-menu/STORY-001-ordering/TASK-002-take-orders.md");
        var plan = takeOrders[takeOrders.IndexOf("## Human test plan", StringComparison.Ordinal)..];
        plan.Should().Contain("- [ ] Run the CLI and order two dishes: the receipt lists both")
            .And.Contain("- [ ] Order nothing: the CLI refuses with a message").And.NotContain("Not written yet");
        takeOrders.Should().Contain("Accept an order of dishes over the CLI").And.Contain("- an empty order is refused");
        var readme = Read("EPIC-001-menu/STORY-003-other-work/TASK-004-write-the-readme.md");
        readme[readme.IndexOf("## Human test plan", StringComparison.Ordinal)..].Should()
            .Contain("Not written yet.", "a task the analysis gave none says so");
    }
}
