using Birko.AI.Models;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-335 (CR-43): whether a task's specification changed since it was assigned is <see cref="SpecificationWatch"/>'s,
/// out of <c>Kobold.cs</c>: the version or content check (TASK-297), the text replaced in the context, and what a resumed
/// run is told (TASK-320). Each run path's use of it stays covered through the Kobold (<c>KoboldSpecificationCheckTests</c>,
/// <c>ResumedSpecificationTests</c>, <c>FirstPromptBudgetTests</c>).
/// </summary>
public class SpecificationWatchTests : IDisposable
{
    private const string Original = "# Menu\n\nA menu page.\n";
    private const string Changed = "# Menu\n\nA menu page with prices.\n";
    private const string Before = "⛔ PROJECT CONSTRAINTS\n- no frameworks\n\n## Project Specification\n\n";
    private const string After = "\n\n## Dependencies\n- [api-1] done\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_watch_{Guid.NewGuid():N}");
    private string Spec => Path.Combine(_dir, "specification.md");

    public SpecificationWatchTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Spec, Original);
    }

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private void Version(int version) =>
        File.WriteAllText(Path.Combine(_dir, "specification.features.json"), $"{{ \"specificationVersion\": {version}, \"features\": [] }}");

    [Fact]
    public async Task An_unchanged_specification_changes_nothing()
    {
        var watch = new SpecificationWatch(Spec, 1, Original);

        (await watch.CheckAsync(Before + Original + After)).Should().BeNull();
        watch.Text.Should().Be(Original);
    }

    [Fact]
    public async Task A_changed_text_replaces_only_the_specification_in_the_context()
    {
        var watch = new SpecificationWatch(Spec, 1, Original);
        File.WriteAllText(Spec, Changed);

        (await watch.CheckAsync(Before + Original + After)).Should().Be(Before + Changed + After);
        watch.Text.Should().Be(Changed);
        (await watch.CheckAsync(Before + Changed + After)).Should().BeNull("the change was taken");
    }

    [Fact]
    public async Task A_new_version_with_the_same_text_counts_as_a_change()
    {
        Version(1);
        var watch = new SpecificationWatch(Spec, 1, Original);
        Version(2);

        (await watch.CheckAsync(Before + Original + After)).Should().NotBeNull();
        (await watch.CheckAsync(Before + Original + After)).Should().BeNull("version 2 is now the one assigned");
    }

    [Fact]
    public async Task A_text_not_found_in_the_context_is_added_under_its_own_heading()
    {
        var watch = new SpecificationWatch(Spec, 1, Original);
        File.WriteAllText(Spec, Changed);

        (await watch.CheckAsync("only constraints")).Should()
            .Be("only constraints\n\n## Project Specification (changed since this task was assigned)\n\n" + Changed);
    }

    [Fact]
    public async Task With_nothing_recorded_at_assignment_the_file_as_it_is_is_the_baseline()
    {
        var watch = new SpecificationWatch(Spec, 1, text: null);

        (await watch.CheckAsync("context")).Should().BeNull();
        File.WriteAllText(Spec, Changed);
        (await watch.CheckAsync("context")).Should().NotBeNull("a change after the baseline is a change");
    }

    [Fact]
    public async Task Without_a_file_there_is_nothing_to_check()
    {
        (await new SpecificationWatch().CheckAsync("context")).Should().BeNull();
        (await new SpecificationWatch(Path.Combine(_dir, "missing.md"), 1, Original).CheckAsync("context")).Should().BeNull();
    }

    // --- what a resumed run is told (TASK-320) ----------------------------------------------------------------------

    private static Message User(string text) => new() { Role = "user", Content = text };

    [Fact]
    public void A_conversation_holding_the_current_text_is_told_nothing()
    {
        var watch = new SpecificationWatch(Spec, 1, Changed);

        watch.ChangeNote(Before + Changed + After, [User(Before + Changed)], () => "spec").Should().BeNull();
    }

    [Fact]
    public void A_conversation_holding_an_older_text_is_told_the_current_one()
    {
        var watch = new SpecificationWatch(Spec, 1, Changed);

        var note = watch.ChangeNote(Before + Changed + After, [User(Before + Original)], () => "the current specification");

        note.Should().StartWith("# The project specification changed while this task was stopped")
            .And.EndWith("the current specification");
    }

    [Fact]
    public void A_first_prompt_cut_to_its_budget_holds_the_text_by_its_fingerprint()
    {
        var watch = new SpecificationWatch(Spec, 1, Changed);

        watch.ChangeNote(Before + Changed + After, [User("cut … " + FirstPromptBudget.Marker(Changed))], () => "spec")
            .Should().BeNull();
    }

    [Fact]
    public void A_text_not_inside_the_context_has_nothing_to_compare()
    {
        var watch = new SpecificationWatch(Spec, 1, Changed);

        watch.ChangeNote("constraints only", [User(Original)], () => "spec").Should().BeNull();
    }
}
