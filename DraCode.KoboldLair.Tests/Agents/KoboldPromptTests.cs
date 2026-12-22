using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Orchestration.Models;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-306 (CR-38): the Kobold's prompt said "you MUST call update_plan_step" twice in one section, listed the
/// <c>reflect</c> tool's arguments (the tool documents itself), asked for an "ERROR ANALYSIS" block nothing read (output
/// tokens on every error), told the model to "mentally verify", and kept a second copy of all of it for a parallel
/// batch, which still lacked the failed/skipped guidance. Both modes now share one plan section and one protocol. The
/// prompt is written by <see cref="KoboldPromptBuilder"/> (TASK-311).
/// </summary>
public class KoboldPromptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_prompt_{Guid.NewGuid():N}");
    public KoboldPromptTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private sealed class NoModel : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> m, List<Tool> t, string s, CancellationToken c = default) => throw new NotSupportedException();
    }

    private Kobold FiveStepKobold()
    {
        var kobold = new Kobold(new CodingAgent(new NoModel(), new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "[cli-1] add the export command", "proj", "# Spec\n\nExport tasks as CSV.");
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            ProjectId = "proj",
            Steps = Enumerable.Range(1, 5).Select(i => new ImplementationStep
            {
                Index = i, Title = $"step {i}", Description = $"do part {i}",
                FilesToCreate = [$"src/part{i}.cs"]
            }).ToList()
        };
        return kobold;
    }

    private static string Plan(string prompt) =>
        prompt.Replace("\r\n", "\n")[prompt.Replace("\r\n", "\n").IndexOf("## Implementation Plan", StringComparison.Ordinal)..];

    /// <summary>The source file's line endings are git's choice; the prompt's are compared as LF.</summary>
    private static string N(string text) => text.Replace("\r\n", "\n");

    private static int Count(string text, string part) =>
        (text.Length - text.Replace(part, "").Length) / part.Length;

    private const string Protocol = """
        ## Working the Plan

        - When a step is done, call `update_plan_step` with status "completed" at once: it saves your progress, so the task can resume if it is interrupted. First check that the step's files exist and hold what the step asked for.
        - A step that fails: status "failed", saying why. A step that should not run: status "skipped", saying why.
        - After a failure, find out why before trying again, and change what you do: the same attempt fails the same way.
        - Call `reflect` every 3 iterations; it can escalate when you are stuck.
        """;

    [Fact]
    public async Task A_run_of_the_whole_plan_gets_this_plan_section()
    {
        var prompt = await new KoboldPromptBuilder(FiveStepKobold()).BuildAsync();

        Plan(prompt).Should().Be(N($$"""
            ## Implementation Plan

            Execute each step in order.

            {{Protocol}}

            [ ] Step 1: step 1
            [ ] Step 2: step 2
            [ ] Step 3: step 3
            [ ] Step 4: step 4
            [ ] Step 5: step 5

            ### Step Details (Progressive)

            **CURRENT STEP 1: step 1** ⭐

            do part 1

            Files to create:
            - src/part1.cs

            **Upcoming Step 2: step 2**

            do part 2

            **Upcoming Step 3: step 3**

            do part 3

            **Later Steps (Summary):**
            [ ] Step 4: step 4
            [ ] Step 5: step 5

            ---

            ## Your Task

            [cli-1] add the export command


            """));
    }

    [Fact]
    public async Task A_parallel_batch_gets_the_same_protocol_and_only_its_steps()
    {
        var kobold = FiveStepKobold();
        kobold.SetAssignedStepIndices([1, 3]);

        var prompt = await new KoboldPromptBuilder(kobold).BuildAsync();

        Plan(prompt).Should().Be(N($$"""
            ## Implementation Plan

            You are executing 2 of the plan's 5 steps; other Kobolds work on the rest at the same time.
            Work only on your steps, in order, and do not change files outside them.

            {{Protocol}}

            [ ] Step 2: step 2
            [ ] Step 4: step 4

            ### Step Details

            **START WITH: Step 2: step 2** ⭐

            do part 2

            Files to create:
            - src/part2.cs

            **Then Step 4: step 4**

            do part 4

            ---

            ## Your Task

            [cli-1] add the export command


            """));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_instruction_is_said_once_and_the_tools_keep_their_own_arguments(bool parallel)
    {
        var kobold = FiveStepKobold();
        if (parallel) kobold.SetAssignedStepIndices([1, 3]);

        var prompt = (await new KoboldPromptBuilder(kobold).BuildAsync()).Replace("\r\n", "\n");

        Count(prompt, "`update_plan_step`").Should().Be(1);
        Count(prompt, "`reflect`").Should().Be(1);
        Count(prompt, N(Protocol)).Should().Be(1);
        prompt.Should().NotContainAny("ERROR ANALYSIS", "progress_percent", "confidence_percent", "escalation_type",
            "mentally", "SELF-REFLECTION PROTOCOL", "ERROR HANDLING PROTOCOL");
    }

    [Fact]
    public async Task The_prompt_for_a_five_step_plan_is_a_third_shorter()
    {
        // Before TASK-306: 4,597 characters for the whole plan, 3,589 for a two-step batch of it.
        var prompt = await new KoboldPromptBuilder(FiveStepKobold()).BuildAsync();

        prompt.Replace("\r\n", "\n").Length.Should().BeLessThan(3_200);
    }

    // --- TASK-311 (CR-43): the prompt is KoboldPromptBuilder's, out of Kobold.cs -----------------------------------

    [Fact]
    public async Task A_task_without_a_plan_gets_no_plan_section_and_is_told_to_keep_the_specification_in_mind()
    {
        var kobold = FiveStepKobold();
        kobold.ImplementationPlan = null;

        var prompt = N(await new KoboldPromptBuilder(kobold).BuildAsync());

        prompt.Should().NotContain("## Implementation Plan").And.NotContain("update_plan_step");
        prompt.Should().Contain("## Project Specification").And.Contain("Export tasks as CSV.");
        prompt.Should().Contain("## Your Task\n\n[cli-1] add the export command");
        prompt.Should().Contain("Keep the project specification in mind");
    }

    [Fact]
    public async Task Building_the_prompt_changes_nothing_on_the_kobold_and_the_kobold_uses_the_builder()
    {
        var kobold = FiveStepKobold();
        var before = System.Text.Json.JsonSerializer.Serialize(kobold.ImplementationPlan);

        var built = await new KoboldPromptBuilder(kobold).BuildAsync();
        var again = await kobold.BuildFullPromptWithPlanAsync();

        again.Should().Be(built);
        System.Text.Json.JsonSerializer.Serialize(kobold.ImplementationPlan).Should().Be(before);
        kobold.Status.Should().Be(KoboldStatus.Assigned);
    }
}
