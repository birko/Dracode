using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-389: what a revised plan's steps are. The planner hears of the steps skipped only because an earlier one failed,
/// every step of the merged plan has a number of its own, and reflections made before the revision say nothing about the
/// steps that replaced the ones they were about.
/// </summary>
public class RevisedPlanStepsTests
{
    /// <summary>Answers a revision with two steps and keeps the prompt it was sent.</summary>
    private sealed class TwoStepPlanner : ILlmProvider
    {
        private int _calls;
        public string Prompt { get; private set; } = "";
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) > 1)
                return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "planned" }] });
            Prompt = messages[0].GetText();
            return Task.FromResult(new LlmResponse
            {
                StopReason = "tool_use",
                Content =
                [
                    new ContentBlock
                    {
                        Type = "tool_use", Id = "p1", Name = "create_implementation_plan",
                        Input = new Dictionary<string, object>
                        {
                            ["steps"] = JsonDocument.Parse(
                                """[{"title":"New parser","description":"another way"},{"title":"New CLI","description":"on the new parser"}]""").RootElement.Clone()
                        }
                    }
                ]
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>1 done, 2 failed, 3 done (independent of 2), 4 skipped because 2 failed, 5 skipped by the Kobold's choice.</summary>
    private static KoboldImplementationPlan FailedPlan()
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = "p", TaskId = "t", TaskDescription = "A word counter", CurrentStepIndex = 3,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Config", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "Parser", Description = "count words", Status = StepStatus.Failed },
                new ImplementationStep { Index = 3, Title = "README", Status = StepStatus.Completed },
                new ImplementationStep { Index = 4, Title = "CLI", Description = "print the count" },
                new ImplementationStep { Index = 5, Title = "Badge", Description = "a build badge" },
            ]
        };
        plan.Steps[3].Skip($"{PlanCoherence.BlockedPrefix} 2 (Parser). Original failure: no tokenizer");
        plan.Steps[4].Skip("No CI here, so no badge");
        return plan;
    }

    private static async Task<(KoboldImplementationPlan Plan, string Prompt)> ReviseAsync(KoboldImplementationPlan plan)
    {
        var provider = new TwoStepPlanner();
        var planner = new KoboldPlannerAgent(provider, new AgentOptions { WorkingDirectory = Path.GetTempPath(), MaxIterations = 3 });
        var revised = await planner.RevisePlanAsync(plan, [], new EscalationAlert { Type = EscalationType.WrongApproach, Summary = "x" });
        return (revised!, provider.Prompt);
    }

    [Fact]
    public async Task The_planner_hears_of_a_step_skipped_only_because_an_earlier_one_failed()
    {
        var (_, prompt) = await ReviseAsync(FailedPlan());

        var toRevise = prompt[prompt.IndexOf("## Steps That Need Revision", StringComparison.Ordinal)..];
        toRevise.Should().Contain("Step 2 [Failed]: Parser")
            .And.Contain("Step 4 [Skipped]: CLI - print the count", "nothing else tells the planner it is still to be done")
            .And.Contain("Original failure: no tokenizer")
            .And.NotContain("Badge", "the Kobold's own choice to skip a step stands");
    }

    [Fact]
    public async Task Every_step_of_a_revised_plan_has_its_own_number()
    {
        var (plan, _) = await ReviseAsync(FailedPlan());

        plan.Steps.Select(s => (s.Index, s.Title)).Should().Equal(
            (1, "Config"), (2, "README"), (3, "New parser"), (4, "New CLI"));
        plan.CurrentStep!.Title.Should().Be("New parser");
    }

    // --- reflections from before the revision ------------------------------------------------------

    private static ReflectionEntry Reflected(int step, int progress, string? blockers = null) => new()
    {
        StepIndex = step, ProgressPercent = progress, ConfidencePercent = 80, Blockers = blockers,
        Timestamp = DateTime.UtcNow.AddMinutes(-5)
    };

    private static async Task<List<EscalationAlert>> ReflectAsync(KoboldImplementationPlan plan, params int[] progress)
    {
        var raised = new List<EscalationAlert>();
        var tool = new ReflectionTool(plan, null, null, "p", "t", Guid.NewGuid(), "csharp", raised.Add, null);
        foreach (var value in progress)
            await tool.ExecuteAsync("", new Dictionary<string, object>
            {
                ["progress_percent"] = value, ["confidence_percent"] = 90, ["decision"] = "continue"
            });
        return raised;
    }

    [Fact]
    public async Task Reflections_from_before_a_revision_do_not_make_the_new_step_stalled()
    {
        var plan = FailedPlan();
        plan.Reflections.AddRange([Reflected(3, 60), Reflected(3, 60), Reflected(3, 60)]);
        (plan, _) = await ReviseAsync(plan);

        (await ReflectAsync(plan, 10, 20)).Should().BeEmpty("the step now numbered 3 was only begun");
    }

    [Fact]
    public async Task A_revised_step_that_stalls_itself_still_escalates_with_its_own_reflections()
    {
        var plan = FailedPlan();
        plan.Reflections.AddRange([Reflected(3, 60), Reflected(3, 60)]);
        (plan, _) = await ReviseAsync(plan);

        var alert = (await ReflectAsync(plan, 30, 30, 30)).Should().ContainSingle().Subject;

        alert.Summary.Should().Contain("Progress stalled").And.Contain("30→30→30");
        alert.ReflectionHistory.Select(r => r.ProgressPercent).Should().Equal(30, 30, 30);
    }

    [Fact]
    public async Task The_monitor_does_not_raise_a_blocker_again_that_a_revision_answered()
    {
        var plan = FailedPlan();
        plan.Reflections.AddRange([Reflected(3, 60, "no tokenizer"), Reflected(3, 60, "no tokenizer"), Reflected(3, 60, "no tokenizer")]);
        ReasoningMonitorService.RepeatedBlocker(plan, 3).Should().Be("no tokenizer");

        (plan, _) = await ReviseAsync(plan);

        ReasoningMonitorService.RepeatedBlocker(plan, 3).Should().BeNull("nothing was reported since the revision");
    }

    [Fact]
    public void When_a_plan_was_revised_is_stored_with_it()
    {
        var plan = FailedPlan();
        plan.StepsRenumbered();

        var back = JsonSerializer.Deserialize<KoboldImplementationPlan>(JsonSerializer.Serialize(plan))!;

        back.RevisedAt.Should().Be(plan.RevisedAt).And.NotBeNull();
        back.RevisedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }
}
