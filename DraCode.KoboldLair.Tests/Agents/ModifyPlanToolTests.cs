using System.Text.Json;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-398 (SH-37): modify_plan reads a model's arguments, which arrive as JSON values (it refused every one), and the
/// plan stays on the step being worked.
/// </summary>
public class ModifyPlanToolTests
{
    private static KoboldImplementationPlan PlanAt(int current, params StepStatus[] steps) => new()
    {
        ProjectId = "p", TaskId = "t", CurrentStepIndex = current,
        Steps = steps.Select((s, i) => new ImplementationStep { Index = i + 1, Title = $"part {i + 1}", Status = s }).ToList()
    };

    private static Task<string> Run(KoboldImplementationPlan plan, object arguments, bool approve = true) =>
        new ModifyPlanTool(plan, planService: null, allowModifications: true, autoApprove: approve)
            .ExecuteAsync("", JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments))!);

    [Fact]
    public async Task A_models_call_is_taken_and_without_approval_only_recorded()
    {
        var plan = PlanAt(0, StepStatus.Pending, StepStatus.Pending);

        (await Run(plan, new { operation = "skip", step_number = 2, reason = "not needed" }, approve: false)).Should().Contain("pending approval");

        plan.Steps[1].Status.Should().Be(StepStatus.Pending);
        plan.ExecutionLog.Should().Contain(e => e.Message.Contains("not needed"));
    }

    [Theory]
    [InlineData("""{"reason":"x"}""", "operation")]
    [InlineData("""{"operation":"skip"}""", "reason")]
    [InlineData("""{"operation":3,"reason":"x"}""", "operation")]
    public async Task A_missing_or_unreadable_argument_is_named(string arguments, string named)
    {
        var tool = new ModifyPlanTool(PlanAt(0, StepStatus.Pending), null, true, true);

        (await tool.ExecuteAsync("", JsonSerializer.Deserialize<Dictionary<string, object>>(arguments)!)).Should().StartWith("Error").And.Contain($"'{named}'");
    }

    [Fact]
    public async Task Skipping_the_step_being_worked_moves_the_plan_on()
    {
        var plan = PlanAt(0, StepStatus.InProgress, StepStatus.Completed, StepStatus.Pending);

        (await Run(plan, new { operation = "skip", step_number = 1, reason = "done elsewhere" })).Should().NotStartWith("Error");

        plan.Steps[0].Status.Should().Be(StepStatus.Skipped);
        plan.CurrentStepIndex.Should().Be(2);
    }

    [Fact]
    public async Task A_step_added_or_moved_before_the_one_being_worked_leaves_the_plan_on_it()
    {
        var plan = PlanAt(1, StepStatus.Completed, StepStatus.InProgress, StepStatus.Pending);
        var working = plan.Steps[1];

        await Run(plan, new { operation = "add", position = 1, title = "setup", description = "first", reason = "missing", files_to_create = new[] { "a.txt" } });
        plan.Steps[plan.CurrentStepIndex].Should().BeSameAs(working);
        plan.Steps[0].FilesToCreate.Should().Equal("a.txt");
        plan.RevisedAt.Should().NotBeNull("the steps have new numbers");

        await Run(plan, new { operation = "reorder", step_number = 4, new_position = 1, reason = "needed first" });
        plan.Steps[plan.CurrentStepIndex].Should().BeSameAs(working);
        plan.Steps.Select(s => s.Index).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task A_finished_step_is_neither_skipped_nor_combined()
    {
        var plan = PlanAt(1, StepStatus.Completed, StepStatus.InProgress);

        (await Run(plan, new { operation = "skip", step_number = 1, reason = "x" })).Should().Contain("already completed");
        (await Run(plan, new { operation = "combine", step_number = 2, next_step_number = 1, reason = "x" })).Should().Contain("already completed");
        (await Run(plan, new { operation = "combine", step_number = 2, next_step_number = 2, reason = "x" })).Should().Contain("same step");

        plan.Steps.Select(s => s.Status).Should().Equal(StepStatus.Completed, StepStatus.InProgress);
    }

    [Fact]
    public async Task A_parallel_batch_changes_only_its_own_steps_and_moves_none()
    {
        var plan = PlanAt(0, StepStatus.Pending, StepStatus.Pending);
        plan.BatchSteps = [0];

        (await Run(plan, new { operation = "skip", step_number = 2, reason = "x" })).Should().Contain("another batch");
        (await Run(plan, new { operation = "reorder", step_number = 1, new_position = 2, reason = "x" })).Should().Contain("parallel batches");
        (await Run(plan, new { operation = "add", position = 1, title = "t", description = "d", reason = "x" })).Should().Contain("parallel batches");
        (await Run(plan, new { operation = "skip", step_number = 1, reason = "x" })).Should().NotStartWith("Error");

        plan.Steps.Select(s => s.Title).Should().Equal("part 1", "part 2");
        plan.Steps[1].Status.Should().Be(StepStatus.Pending);
    }
}
