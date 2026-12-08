using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A blocker written as "None" is no blocker (TASK-261, seen live: the model filled <c>blockers</c> with "None" and the
/// monitor escalated a healthy task as "Same blocker reported 3 consecutive times: None", which then reached a person's
/// card as "Why: None."). The reflect tool stores none; the monitor, the notes and the cards read an older stored "None"
/// as none too.
/// </summary>
public class ReflectionBlockersTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("None")]
    [InlineData("none.")]
    [InlineData("None — the required live-test escalation was already raised; continuing the task normally.")]
    [InlineData("N/A")]
    [InlineData("n/a")]
    [InlineData("No blockers")]
    [InlineData("No blocker.")]
    [InlineData("No blockers so far")]
    [InlineData("Nothing")]
    [InlineData("-")]
    public void These_say_there_is_no_blocker(string? text) => ReflectionBlockers.Meaningful(text).Should().BeNull();

    [Theory]
    [InlineData("None of the tests pass")]
    [InlineData("Nothing renders in the browser")]
    [InlineData("fetch() is blocked by CORS")]
    [InlineData("No network access to the package index")]
    public void These_are_real_blockers(string text) => ReflectionBlockers.Meaningful(text).Should().Be(text);

    private static ReflectionEntry R(string? blockers) => new() { Blockers = blockers };

    [Fact]
    public void Three_Nones_in_a_row_are_no_repeated_blocker()
    {
        ReflectionBlockers.Repeated([R("None"), R("None."), R("none")], 3).Should().BeNull();
    }

    [Fact]
    public void The_same_real_blocker_three_times_is_repeated_whatever_its_case()
    {
        ReflectionBlockers.Repeated([R("CORS blocks fetch()"), R("cors blocks fetch()"), R("CORS blocks fetch()")], 3)
            .Should().Be("CORS blocks fetch()");
    }

    [Fact]
    public void A_None_among_real_blockers_breaks_the_run()
    {
        ReflectionBlockers.Repeated([R("CORS blocks fetch()"), R("None"), R("CORS blocks fetch()")], 3).Should().BeNull();
    }

    [Fact]
    public void The_latest_real_blocker_skips_a_later_None()
    {
        ReflectionBlockers.Latest([R("CORS blocks fetch()"), R("None — carrying on")]).Should().Be("CORS blocks fetch()");
        ReflectionBlockers.Latest([R("None")]).Should().BeNull();
    }

    [Fact]
    public void The_reflect_tool_stores_no_blocker_for_None()
    {
        var plan = new KoboldImplementationPlan { ProjectId = "p", TaskId = "t", Steps = [new() { Index = 1, Title = "s" }] };
        var tool = new ReflectionTool(plan, null, null, "p", "t", Guid.NewGuid(), "coding", _ => { }, null);

        tool.ExecuteAsync("", new Dictionary<string, object>
        {
            ["progress_percent"] = 50, ["confidence_percent"] = 90, ["decision"] = "continue", ["blockers"] = "None"
        }).GetAwaiter().GetResult();

        plan.Reflections.Should().ContainSingle().Which.Blockers.Should().BeNull();
    }

    [Fact]
    public void A_note_falls_back_to_the_escalation_summary_when_the_only_blockers_say_None()
    {
        var alert = new EscalationAlert
        {
            Id = "e", Type = EscalationType.WrongApproach, Summary = "the approach does not work",
            ReflectionHistory = [R("None"), R("None.")]
        };

        EscalationResolutionNote.ForRevision(alert, new KoboldImplementationPlan()).Text
            .Should().Contain("(the approach does not work)").And.NotContain("(None");
    }
}
