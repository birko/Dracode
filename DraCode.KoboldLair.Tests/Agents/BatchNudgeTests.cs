using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-325: a plan run whose model ends its turn with steps open is told once which steps are open (TASK-288). The
/// message read the whole plan, and a parallel batch's copy holds its siblings' steps as Pending, so a batch whose own
/// steps were done was told to work on a sibling's, beside the Kobold doing it. A batch now reads only its own steps.
/// </summary>
public class BatchNudgeTests
{
    /// <summary>Step 1 is the sibling's, step 2 this batch's (index 1), as a batch copy loaded before the sibling ran.</summary>
    private static KoboldImplementationPlan BatchCopy(StepStatus own, IReadOnlyList<int>? batch = null) => new()
    {
        BatchSteps = batch ?? [1],
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "sibling's step", Status = StepStatus.Pending },
            new ImplementationStep { Index = 2, Title = "own step", Status = own },
        ]
    };

    [Fact]
    public void A_batch_whose_own_step_is_done_is_not_sent_to_a_siblings_step()
    {
        Kobold.OpenStepsNudge(BatchCopy(StepStatus.Completed)).Should().BeNull();
    }

    [Fact]
    public void A_batch_whose_own_step_is_open_is_told_that_step_only()
    {
        var nudge = Kobold.OpenStepsNudge(BatchCopy(StepStatus.Pending));

        nudge.Should().StartWith("Step 2 (own step) is still open").And.NotContain("Step 1");
    }

    [Fact]
    public void A_batch_with_a_failed_step_of_its_own_is_not_nudged_to_its_open_one()
    {
        var plan = BatchCopy(StepStatus.Failed, batch: [1, 2]);
        plan.Steps.Add(new ImplementationStep { Index = 3, Title = "own next step", Status = StepStatus.Pending });

        Kobold.OpenStepsNudge(plan).Should().BeNull("the run's verdict settles a failed step");
    }

    [Fact]
    public void A_plan_with_no_batch_is_read_whole_as_before()
    {
        var plan = BatchCopy(StepStatus.Completed);
        plan.BatchSteps = null;

        Kobold.OpenStepsNudge(plan).Should().StartWith("Step 1 (sibling's step) is still open",
            "outside parallel mode every step is the run's own");
    }
}
