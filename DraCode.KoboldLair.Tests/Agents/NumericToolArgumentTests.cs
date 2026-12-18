using System.Text.Json;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-301: <c>update_plan_step</c> and <c>reflect</c> read their integer arguments with <c>JsonElement.GetInt32()</c>,
/// so a model sending <c>"3"</c> or <c>3.0</c> got a .NET type error, and <c>reflect</c> read anything else it could not
/// parse as 0: an unreadable confidence, under the escalation threshold, escalated. Both now take an integer, a
/// whole-number float and either as text, and refuse anything else naming the argument.
/// </summary>
public class NumericToolArgumentTests
{
    private static object Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static KoboldImplementationPlan Plan() => new()
    {
        ProjectId = "p", TaskId = "t",
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "a" },
            new ImplementationStep { Index = 2, Title = "b" },
            new ImplementationStep { Index = 3, Title = "c" },
        ]
    };

    [Theory]
    [InlineData("3")]
    [InlineData("\"3\"")]
    [InlineData("3.0")]
    [InlineData("\" 3.0 \"")]
    public async Task Update_plan_step_reads_a_whole_number_however_it_is_written(string sent)
    {
        var plan = Plan();
        var tool = new UpdatePlanStepTool(plan, service: null);

        var reply = await tool.ExecuteAsync(Path.GetTempPath(),
            new Dictionary<string, object> { ["step_index"] = Json(sent), ["status"] = "skipped", ["output"] = "not needed" });

        reply.Should().NotStartWith("Error");
        plan.Steps[2].Status.Should().Be(StepStatus.Skipped, "step 3 was meant");
    }

    [Theory]
    [InlineData("\"three\"", "got \"three\"")]
    [InlineData("2.5", "got 2.5")]
    [InlineData("true", "got true")]
    public async Task Update_plan_step_refuses_anything_else_naming_the_argument(string sent, string shown)
    {
        var plan = Plan();
        var tool = new UpdatePlanStepTool(plan, service: null);

        var reply = await tool.ExecuteAsync(Path.GetTempPath(),
            new Dictionary<string, object> { ["step_index"] = Json(sent), ["status"] = "completed" });

        reply.Should().StartWith("Error: 'step_index' must be a whole number").And.Contain(shown);
        plan.Steps.Should().OnlyContain(s => s.Status == StepStatus.Pending);
    }

    [Fact]
    public async Task Update_plan_step_names_a_missing_step_index()
    {
        var reply = await new UpdatePlanStepTool(Plan(), service: null).ExecuteAsync(Path.GetTempPath(),
            new Dictionary<string, object> { ["status"] = "completed" });

        reply.Should().StartWith("Error: 'step_index' is required");
    }

    private static (ReflectionTool Tool, KoboldImplementationPlan Plan, List<EscalationAlert> Escalations) Reflect()
    {
        var plan = Plan();
        var escalations = new List<EscalationAlert>();
        return (new ReflectionTool(plan, null, null, "p", "t", Guid.NewGuid(), "csharp", escalations.Add, null), plan, escalations);
    }

    [Theory]
    [InlineData("80", "\"70\"")]
    [InlineData("80.0", "70.0")]
    [InlineData("\"80\"", "\"70.0\"")]
    public async Task Reflect_reads_whole_numbers_however_they_are_written(string progress, string confidence)
    {
        var (tool, plan, escalations) = Reflect();

        var reply = await tool.ExecuteAsync(Path.GetTempPath(), new Dictionary<string, object>
        {
            ["progress_percent"] = Json(progress), ["confidence_percent"] = Json(confidence), ["decision"] = "continue"
        });

        reply.Should().NotStartWith("Error");
        plan.Reflections.Should().ContainSingle().Which.ConfidencePercent.Should().Be(70);
        plan.Reflections[0].ProgressPercent.Should().Be(80);
        escalations.Should().BeEmpty();
    }

    [Fact]
    public async Task Reflect_refuses_an_unreadable_confidence_rather_than_reading_it_as_zero_and_escalating()
    {
        var (tool, plan, escalations) = Reflect();

        var reply = await tool.ExecuteAsync(Path.GetTempPath(), new Dictionary<string, object>
        {
            ["progress_percent"] = Json("50"), ["confidence_percent"] = Json("\"high\""), ["decision"] = "continue"
        });

        reply.Should().StartWith("Error: 'confidence_percent' must be a whole number").And.Contain("\"high\"");
        plan.Reflections.Should().BeEmpty();
        escalations.Should().BeEmpty("an unreadable confidence is not a confidence of 0");
    }

    [Fact]
    public async Task Reflect_names_a_missing_progress()
    {
        var (tool, plan, _) = Reflect();

        var reply = await tool.ExecuteAsync(Path.GetTempPath(), new Dictionary<string, object>
        {
            ["confidence_percent"] = Json("70"), ["decision"] = "continue"
        });

        reply.Should().StartWith("Error: 'progress_percent' is required");
        plan.Reflections.Should().BeEmpty();
    }
}
