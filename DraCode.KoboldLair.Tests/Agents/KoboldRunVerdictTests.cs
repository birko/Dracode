using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-282 (CR-2, CR-3, CR-4): one place, <see cref="RunOutcomePolicy"/>, decides how a Kobold's run ended, for all three
/// run paths. A plan with a failed step (or a step skipped because one failed) is not Done; a run without a plan is Done
/// only when the model ended its turn having done something; and failure is read from how the run stopped, never from
/// words such as "error:" and "provider" in the model's last reply.
/// </summary>
public class KoboldRunVerdictTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_verdict_{Guid.NewGuid():N}");

    public KoboldRunVerdictTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(script(++_calls));

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TouchTool : Tool
    {
        public override string Name => "touch";
        public override string Description => "test tool";
        public override object? InputSchema => new { type = "object" };

        // Nothing cancellable: it only answers
        public override Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    private static LlmResponse ToolUse(string name, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = name, Input = input }]
    };

    private static LlmResponse Step(int index, string status, string? output = null) =>
        ToolUse("update_plan_step", output == null
            ? new Dictionary<string, object> { ["step_index"] = index, ["status"] = status }
            : new Dictionary<string, object> { ["step_index"] = index, ["status"] = status, ["output"] = output });

    private static readonly LlmResponse Touch = ToolUse("touch", new Dictionary<string, object>());

    private static LlmResponse Reply(string? text) => new()
    {
        StopReason = "end_turn",
        Content = text == null ? [] : [new ContentBlock { Type = "text", Text = text }]
    };

    private const string GoodWorkWithScaryWords = "Fixed error: AuthProvider was null, so the provider is now injected.";

    private Kobold KoboldOn(Func<int, LlmResponse> script, bool withPlan)
    {
        var agent = new CodingAgent(new ScriptedProvider(script), new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        agent.AddTool(new TouchTool());
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "build the API");
        if (withPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                Steps =
                [
                    new ImplementationStep { Index = 1, Title = "write the store", FilesToCreate = ["never-1.cs"] },
                    new ImplementationStep { Index = 2, Title = "write the routes", FilesToCreate = ["never-2.cs"] },
                ]
            };
        return kobold;
    }

    // A failure classified permanent, so the step fails at once rather than going back for a retry
    private static Func<int, LlmResponse> FailFirstStepThenComplete => call => call switch
    {
        1 => Step(1, "failed", "syntax error in the generated store"),
        2 => Step(2, "completed"),
        _ => Reply("all steps handled"),
    };

    // --- CR-2: a failed step is not a finished plan ---

    [Fact]
    public async Task The_enhanced_plan_path_fails_a_run_whose_step_failed()
    {
        var kobold = KoboldOn(FailFirstStepThenComplete, withPlan: true);

        await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 10);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("Step 1 (write the store) failed").And.Contain("syntax error");
        kobold.ImplementationPlan!.Status.Should().Be(PlanStatus.Failed, "the next run plans afresh rather than resume a failed plan");
    }

    [Fact]
    public async Task The_basic_plan_path_fails_a_run_whose_step_failed()
    {
        var kobold = KoboldOn(FailFirstStepThenComplete, withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("Step 1 (write the store) failed");
    }

    [Fact]
    public async Task Update_plan_step_does_not_call_a_plan_with_a_failed_step_complete()
    {
        var plan = new KoboldImplementationPlan
        {
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "a" },
                new ImplementationStep { Index = 2, Title = "b" },
            ]
        };
        var tool = new DraCode.KoboldLair.Agents.Tools.UpdatePlanStepTool(plan, service: null);

        await tool.ExecuteAsync(_dir, new Dictionary<string, object> { ["step_index"] = 1, ["status"] = "failed", ["output"] = "syntax error" });
        var reply = await tool.ExecuteAsync(_dir, new Dictionary<string, object> { ["step_index"] = 2, ["status"] = "completed" });

        reply.Should().NotContain("Plan execution complete").And.Contain("will end as failed");
    }

    [Fact]
    public void A_step_skipped_because_a_step_it_depends_on_failed_fails_the_plan()
    {
        // The failed step was redone later; the step skipped for it never was
        var plan = new KoboldImplementationPlan
        {
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "a", Status = StepStatus.Completed },
                new ImplementationStep
                {
                    Index = 2, Title = "b", Status = StepStatus.Skipped,
                    Output = $"{PlanCoherence.BlockedPrefix} 1 (a). Needs its files."
                },
            ]
        };

        var verdict = RunOutcomePolicy.FromPlan(plan);

        verdict.Kind.Should().Be(RunVerdictKind.Failed);
        verdict.Error.Should().Contain("Step 2 (b) was not done");
    }

    [Fact]
    public void A_step_skipped_for_a_reason_of_its_own_still_lets_the_plan_finish()
    {
        var plan = new KoboldImplementationPlan
        {
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "a", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "b", Status = StepStatus.Skipped, Output = "already exists" },
            ]
        };

        RunOutcomePolicy.FromPlan(plan).Should().Be(RunVerdict.Done);
    }

    // --- CR-3: a run without a plan is Done only when the model finished ---

    [Fact]
    public async Task A_run_without_a_plan_that_ran_out_of_iterations_is_not_done()
    {
        var kobold = KoboldOn(_ => Touch, withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 2);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("iterations");
    }

    [Fact]
    public async Task A_run_without_a_plan_that_got_only_an_empty_reply_is_not_done()
    {
        var kobold = KoboldOn(_ => Reply(null), withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("empty reply");
    }

    [Fact]
    public async Task A_run_without_a_plan_cut_at_the_output_limit_is_not_done()
    {
        var kobold = KoboldOn(_ => new LlmResponse { StopReason = "max_tokens", Content = [new ContentBlock { Type = "text", Text = "Here is the fi" }] },
            withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("cut off");
    }

    [Fact]
    public async Task The_basic_plan_path_without_a_plan_that_ran_out_of_iterations_is_not_done()
    {
        var kobold = KoboldOn(_ => Touch, withPlan: false);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        kobold.Status.Should().Be(KoboldStatus.Failed);
    }

    [Fact]
    public async Task A_run_without_a_plan_that_worked_and_ended_its_turn_is_done()
    {
        var kobold = KoboldOn(call => call == 1 ? Touch : Reply("Wrote the store."), withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Done);
    }

    // --- CR-4: failure is how the run stopped, not words in the reply ---

    [Fact]
    public async Task A_reply_mentioning_an_error_and_a_provider_does_not_fail_a_run_without_a_plan()
    {
        var kobold = KoboldOn(call => call == 1 ? Touch : Reply(GoodWorkWithScaryWords), withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 5);

        kobold.Status.Should().Be(KoboldStatus.Done);
        kobold.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task A_reply_mentioning_an_error_and_a_provider_does_not_fail_a_plan_run()
    {
        // Step 2 is still open when the model ends its turn: the run is unfinished, and is resumed, never failed for its words
        var kobold = KoboldOn(call => call == 1 ? Step(1, "completed") : Reply(GoodWorkWithScaryWords), withPlan: true);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        kobold.Status.Should().Be(KoboldStatus.Working);
        kobold.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task A_model_call_that_fails_still_fails_the_run_with_the_providers_error()
    {
        var failure = new LlmFailure(LlmFailureKind.Billing, 402);
        var kobold = KoboldOn(_ => LlmResponse.Error("Payment required", failure), withPlan: false);

        await kobold.StartWorkingAsync(maxIterations: 3);

        kobold.Status.Should().Be(KoboldStatus.Failed);
        kobold.ErrorMessage.Should().Contain("LLM request failed: Payment required");
        kobold.Failure.Should().Be(failure);
    }

    [Fact]
    public void A_task_waiting_on_a_person_is_parked_whatever_the_run_did()
    {
        RunOutcomePolicy.Decide(AgentRunOutcome.LlmFailed, "boom", "error", plan: null, parked: true, [])
            .Should().Be(RunVerdict.Parked);
    }
}
