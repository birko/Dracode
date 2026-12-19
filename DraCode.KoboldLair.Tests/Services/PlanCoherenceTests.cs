using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The cross-step coherence check (TASK-028, FEATURE-034). When a step fails for good, is skipped, or completes with
/// output a later step uses, one small model call checks the later steps; those whose assumption no longer holds are
/// revised in place (completed and earlier steps untouched), and a revision too large for that, or a second one of the
/// same step, escalates WrongApproach. A healthy step nothing depends on costs no call. Off unless
/// <c>Planning:CoherenceCheck</c> is on.
/// </summary>
public class PlanCoherenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_coherence_{Guid.NewGuid():N}");

    public PlanCoherenceTests()
    {
        Directory.CreateDirectory(_dir);
        // The plan's files exist, so a step the model marks completed is accepted (TASK-283)
        foreach (var file in new[] { "config.py", "parser.py", "README.md", "cli.py", "test_cli.py" })
            KoboldRunHooksTests.WrittenAnHourAgo(Path.Combine(_dir, file));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>1: config (done) → 2: parser.py → 3: README (independent) → 4: cli.py using parser.py → 5: tests of cli.py.</summary>
    private static KoboldImplementationPlan Plan() => new()
    {
        ProjectId = "p", TaskId = "t", TaskDescription = "A word counter",
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "Config", Status = StepStatus.Completed, FilesToCreate = ["config.py"] },
            new ImplementationStep { Index = 2, Title = "Parser", Description = "count_words in parser.py", FilesToCreate = ["parser.py"] },
            new ImplementationStep { Index = 3, Title = "README", Description = "Document usage", FilesToCreate = ["README.md"] },
            new ImplementationStep { Index = 4, Title = "CLI", Description = "Call count_words from parser.py", FilesToCreate = ["cli.py"] },
            new ImplementationStep { Index = 5, Title = "Tests", Description = "Test the CLI", FilesToCreate = ["test_cli.py"], FilesToModify = ["cli.py"] },
        ]
    };

    private static ImplementationStep Step(KoboldImplementationPlan plan, int index) => plan.Steps.First(s => s.Index == index);

    private static StepRevision Revise(int step, string assumption = "it calls count_words, but parser.py defines word_count") =>
        new(step, assumption, $"Revised {step}", $"Revised description {step}", [$"new{step}.py"], []);

    // --- which steps are checked --------------------------------------------------------------------

    [Fact]
    public void A_step_that_failed_or_was_skipped_puts_every_later_pending_or_blocked_step_in_question()
    {
        var plan = Plan();
        Step(plan, 4).Skip($"{PlanCoherence.BlockedPrefix} 2 (Parser). Original failure: x");
        Step(plan, 5).Skip("The Kobold chose to skip it"); // not blocked: the Kobold's own decision stands

        foreach (var status in new[] { StepStatus.Failed, StepStatus.Skipped })
            PlanCoherence.ToCheck(plan, Step(plan, 2), status).Select(s => s.Index).Should().Equal(3, 4);
    }

    [Fact]
    public void A_completed_step_is_checked_only_when_a_later_step_uses_what_it_wrote()
    {
        var plan = Plan();

        PlanCoherence.ToCheck(plan, Step(plan, 2), StepStatus.Completed).Select(s => s.Index)
            .Should().Equal([3, 4, 5], "step 4 names parser.py");
        PlanCoherence.ToCheck(plan, Step(plan, 3), StepStatus.Completed)
            .Should().BeEmpty("nothing later uses README.md, so no call is made");
        PlanCoherence.ToCheck(plan, Step(plan, 4), StepStatus.Completed).Select(s => s.Index)
            .Should().Equal([5], "step 5 modifies cli.py");
        PlanCoherence.ToCheck(plan, Step(plan, 4), StepStatus.InProgress).Should().BeEmpty();
    }

    [Fact]
    public void A_step_that_writes_nothing_has_no_consumers()
    {
        var plan = Plan();
        Step(plan, 2).FilesToCreate.Clear();

        PlanCoherence.ToCheck(plan, Step(plan, 2), StepStatus.Completed).Should().BeEmpty();
    }

    [Fact]
    public void A_later_step_consumes_a_file_it_edits_creates_or_names()
    {
        var producer = new ImplementationStep { Index = 1, FilesToCreate = ["src/parser.py"], FilesToModify = ["setup.cfg"] };

        PlanCoherence.Consumes(producer, new ImplementationStep { FilesToModify = ["SRC/Parser.py"] }).Should().BeTrue();
        PlanCoherence.Consumes(producer, new ImplementationStep { FilesToCreate = ["setup.cfg"] }).Should().BeTrue();
        PlanCoherence.Consumes(producer, new ImplementationStep { Description = "import from parser.py" }).Should().BeTrue();
        PlanCoherence.Consumes(producer, new ImplementationStep { ExpectedContent = ["reads setup.cfg"] }).Should().BeTrue();
        PlanCoherence.Consumes(producer, new ImplementationStep { Description = "write the docs", FilesToCreate = ["docs.md"] }).Should().BeFalse();
    }

    // --- the verdict ---------------------------------------------------------------------------------

    [Fact]
    public void A_verdict_parses_with_its_revised_steps()
    {
        var v = CoherenceVerdict.Parse("""
            { "affected": [ { "step": 4, "assumption": "parser.py defines word_count", "title": "CLI", "description": "Call word_count",
                              "filesToCreate": ["cli.py"], "filesToModify": [] } ] }
            """)!;

        v.Affected.Should().ContainSingle();
        v.Affected[0].Should().BeEquivalentTo(new StepRevision(4, "parser.py defines word_count", "CLI", "Call word_count", ["cli.py"], []));
    }

    [Theory]
    [InlineData("""{ "affected": [] }""", 0)]
    [InlineData("""{ "affected": [ { "step": 4, "description": "d" } ] }""", 0)]     // no assumption: left out
    [InlineData("""{ "affected": [ { "step": 4, "assumption": "a" } ] }""", 0)]     // no description: left out
    [InlineData("""{ "affected": [ { "assumption": "a", "description": "d" } ] }""", 0)]
    [InlineData("""{ "affected": [ { "step": 4, "assumption": "a", "description": "d" }, 7 ] }""", 1)]
    public void Entries_nobody_can_explain_are_left_out(string json, int count)
    {
        CoherenceVerdict.Parse(json)!.Affected.Should().HaveCount(count);
    }

    [Theory]
    [InlineData("all good")]
    [InlineData("""{ "steps": [] }""")]
    [InlineData("""[ 1, 2 ]""")]
    [InlineData("")]
    public void A_reply_without_the_object_is_no_verdict(string json)
    {
        CoherenceVerdict.Parse(json).Should().BeNull();
    }

    // --- applying it ---------------------------------------------------------------------------------

    [Fact]
    public void All_holding_changes_nothing()
    {
        var plan = Plan();

        var outcome = PlanCoherence.Apply(plan, Step(plan, 2), PlanCoherence.Revisable(plan, Step(plan, 2)), CoherenceVerdict.Holds);

        outcome.Kind.Should().Be(CoherenceOutcomeKind.Holds);
        plan.Steps.Select(s => s.Title).Should().Equal("Config", "Parser", "README", "CLI", "Tests");
    }

    [Fact]
    public void An_affected_step_is_rewritten_in_place_and_nothing_else_moves()
    {
        var plan = Plan();
        Step(plan, 2).Complete("parser.py defines word_count");
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2));

        var outcome = PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4)]));

        outcome.Kind.Should().Be(CoherenceOutcomeKind.Revised);
        outcome.Revised.Should().Equal(4);
        outcome.Note.Should().Contain("Step 4: Revised 4").And.Contain("parser.py defines word_count");
        var four = Step(plan, 4);
        (four.Title, four.Description, four.Status).Should().Be(("Revised 4", "Revised description 4", StepStatus.Pending));
        four.FilesToCreate.Should().Equal("new4.py");
        four.FilesToModify.Should().BeEmpty();
        plan.Steps.Where(s => s.Index != 4).Select(s => s.Title).Should().Equal("Config", "Parser", "README", "Tests");
        Step(plan, 1).Status.Should().Be(StepStatus.Completed);
        plan.CoherenceRevisedSteps.Should().Equal(4);
        plan.ExecutionLog.Should().Contain(e => e.Message.Contains("Step 4 revised by the coherence check after step 2"));
    }

    [Fact]
    public void A_revision_without_a_title_keeps_the_title()
    {
        var plan = Plan();
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2));

        PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([new StepRevision(4, "a", "", "d", [], [])]));

        Step(plan, 4).Title.Should().Be("CLI");
    }

    [Fact]
    public void A_blocked_step_the_check_rewrites_runs_again()
    {
        var plan = Plan();
        Step(plan, 2).Fail("no tokenizer available");
        Step(plan, 4).Skip($"{PlanCoherence.BlockedPrefix} 2 (Parser). Original failure: no tokenizer available");
        Step(plan, 4).ErrorMessage = "old";
        var offered = PlanCoherence.ToCheck(plan, Step(plan, 2), StepStatus.Failed);

        PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4, "parser.py will not exist")]));

        Step(plan, 4).Status.Should().Be(StepStatus.Pending);
        Step(plan, 4).Output.Should().BeNull();
        Step(plan, 4).ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void A_step_that_was_not_offered_is_never_touched()
    {
        var plan = Plan();
        var offered = PlanCoherence.Revisable(plan, Step(plan, 4)); // step 5 only

        var outcome = PlanCoherence.Apply(plan, Step(plan, 4), offered, new CoherenceVerdict([Revise(1), Revise(2), Revise(4)]));

        outcome.Kind.Should().Be(CoherenceOutcomeKind.Holds);
        plan.Steps.Select(s => s.Title).Should().Equal("Config", "Parser", "README", "CLI", "Tests");
    }

    [Fact]
    public void A_step_named_twice_is_revised_once()
    {
        var plan = Plan();
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2));

        var outcome = PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4), Revise(4, "again")]));

        outcome.Revised.Should().Equal(4);
        plan.CoherenceRevisedSteps.Should().Equal(4);
    }

    [Fact]
    public void A_step_the_check_revised_before_is_not_revised_again_and_escalates()
    {
        var plan = Plan();
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2));
        PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4)]));
        var revisedOnce = Step(plan, 4).Description;

        var outcome = PlanCoherence.Apply(plan, Step(plan, 3), PlanCoherence.Revisable(plan, Step(plan, 3)),
            new CoherenceVerdict([Revise(4, "README says cli.py is gone")]));

        outcome.Kind.Should().Be(CoherenceOutcomeKind.Escalate);
        outcome.Note.Should().StartWith(PlanCoherence.EscalationPrefix).And.Contain("step(s) 4").And.Contain("README says cli.py is gone");
        Step(plan, 4).Description.Should().Be(revisedOnce, "no oscillation");
    }

    [Fact]
    public void More_than_half_of_the_remaining_steps_escalates()
    {
        var plan = Plan();
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2)); // 3, 4, 5

        var outcome = PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4), Revise(5)]));

        outcome.Kind.Should().Be(CoherenceOutcomeKind.Escalate);
        outcome.Note.Should().Contain("2 of the 3 remaining steps");
        Step(plan, 4).Title.Should().Be("CLI");
        plan.CoherenceRevisedSteps.Should().BeEmpty();
    }

    [Fact]
    public void Half_or_a_single_last_step_is_revised_in_place()
    {
        var plan = Plan();
        plan.Steps.Add(new ImplementationStep { Index = 6, Title = "Package" });
        var offered = PlanCoherence.Revisable(plan, Step(plan, 2)); // 3, 4, 5, 6
        PlanCoherence.Apply(plan, Step(plan, 2), offered, new CoherenceVerdict([Revise(4), Revise(5)]))
            .Kind.Should().Be(CoherenceOutcomeKind.Revised, "two of four is half, not more");

        var single = Plan();
        PlanCoherence.Apply(single, Step(single, 4), PlanCoherence.Revisable(single, Step(single, 4)), new CoherenceVerdict([Revise(5)]))
            .Kind.Should().Be(CoherenceOutcomeKind.Revised, "one step left: an escalation would only revise that one step too");
    }

    // --- update_plan_step runs it --------------------------------------------------------------------

    private sealed class FakeCheck(Func<IReadOnlyList<ImplementationStep>, CoherenceVerdict?> answer) : IPlanCoherenceCheck
    {
        public List<(int Changed, StepStatus Status, int[] Later)> Calls { get; } = new();

        public Task<CoherenceVerdict?> CheckAsync(KoboldImplementationPlan plan, ImplementationStep changed, StepStatus status,
            IReadOnlyList<ImplementationStep> later, string workingDirectory, CancellationToken cancellationToken = default)
        {
            Calls.Add((changed.Index, status, later.Select(s => s.Index).ToArray()));
            return Task.FromResult(answer(later));
        }
    }

    private static (UpdatePlanStepTool Tool, List<EscalationAlert> Alerts) ToolFor(KoboldImplementationPlan plan, IPlanCoherenceCheck? check)
    {
        var alerts = new List<EscalationAlert>();
        plan.CurrentStepIndex = plan.Steps.FindIndex(s => s.Status != StepStatus.Completed);
        return (new UpdatePlanStepTool(plan, null, coherenceCheck: check, onEscalation: alerts.Add, koboldId: Guid.NewGuid(), agentType: "python"), alerts);
    }

    private static Dictionary<string, object> Update(int step, string status, string output) => new()
    {
        ["step_index"] = step, ["status"] = status, ["output"] = output
    };

    [Fact]
    public async Task A_step_whose_output_breaks_a_later_step_revises_only_that_step()
    {
        var plan = Plan();
        var check = new FakeCheck(_ => new CoherenceVerdict([Revise(4, "it calls count_words, but parser.py defines word_count")]));
        var (tool, alerts) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "completed", "parser.py defines word_count"));

        check.Calls.Should().ContainSingle().Which.Should().BeEquivalentTo((2, StepStatus.Completed, new[] { 3, 4, 5 }));
        reply.Should().Contain("The coherence check revised 1 later step(s) after step 2").And.Contain("Step 4: Revised 4");
        Step(plan, 4).Description.Should().Be("Revised description 4");
        plan.Steps.Where(s => s.Index != 4).Select(s => s.Title).Should().Equal("Config", "Parser", "README", "Tests");
        Step(plan, 2).Status.Should().Be(StepStatus.Completed);
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_healthy_step_nothing_depends_on_makes_no_call()
    {
        var plan = Plan();
        plan.Steps[1].Status = StepStatus.Completed;
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        var (tool, _) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(3, "completed", "README written"));

        check.Calls.Should().BeEmpty();
        reply.Should().NotContain("coherence");
    }

    [Fact]
    public async Task All_holding_leaves_the_plan_and_says_nothing()
    {
        var plan = Plan();
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        var (tool, alerts) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "completed", "as planned"));

        check.Calls.Should().ContainSingle();
        reply.Should().NotContain("coherence").And.NotContain("ESCALATION");
        plan.Steps.Select(s => s.Title).Should().Equal("Config", "Parser", "README", "CLI", "Tests");
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_transient_failure_retried_is_not_checked()
    {
        var plan = Plan();
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        var (tool, _) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "failed", "connection timed out"));

        reply.Should().Contain("RETRY SCHEDULED");
        reply.Should().NotContain("ERROR ANALYSIS", "nothing reads such a block (TASK-306)");
        check.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_that_fails_for_good_offers_its_blocked_dependents_to_the_check()
    {
        var plan = Plan();
        Step(plan, 4).FilesToModify.Add("parser.py"); // depends on step 2's file, so it is auto-skipped
        var check = new FakeCheck(_ => new CoherenceVerdict([Revise(4, "parser.py will not exist; use str.split")]));
        var (tool, _) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "failed", "syntax error in the tokenizer grammar"));

        check.Calls.Should().ContainSingle().Which.Later.Should().Equal(3, 4, 5);
        Step(plan, 4).Status.Should().Be(StepStatus.Pending, "rewritten to work without the failed output");
        reply.Should().Contain("Step 4: Revised 4");
    }

    [Fact]
    public async Task A_revision_too_large_escalates_WrongApproach_and_changes_no_step()
    {
        var plan = Plan();
        var check = new FakeCheck(later => new CoherenceVerdict(later.Select(s => Revise(s.Index)).ToList()));
        var (tool, alerts) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "completed", "rewrote the parser as a class"));

        var alert = alerts.Should().ContainSingle().Subject;
        alert.Type.Should().Be(EscalationType.WrongApproach);
        alert.Source.Should().Be(EscalationSource.ReflectionTool);
        alert.Summary.Should().StartWith(PlanCoherence.EscalationPrefix).And.Contain("3 of the 3 remaining steps");
        alert.TaskId.Should().Be("t");
        alert.AgentType.Should().Be("python");
        plan.Escalations.Should().ContainSingle().Which.Should().BeSameAs(alert);
        reply.Should().Contain("ESCALATION RAISED: WrongApproach");
        plan.Steps.Select(s => s.Title).Should().Equal("Config", "Parser", "README", "CLI", "Tests");
    }

    [Fact]
    public async Task No_usable_answer_leaves_the_plan_as_planned()
    {
        var plan = Plan();
        var check = new FakeCheck(_ => null);
        var (tool, alerts) = ToolFor(plan, check);

        var reply = await tool.ExecuteAsync(_dir, Update(2, "completed", "done"));

        reply.Should().StartWith("✅ Step 2 marked as completed").And.NotContain("coherence");
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_revised_once_and_contradicted_again_escalates_rather_than_oscillate()
    {
        var plan = Plan();
        var check = new FakeCheck(_ => new CoherenceVerdict([Revise(5, "cli.py changed again")]));
        var (tool, alerts) = ToolFor(plan, check);

        await tool.ExecuteAsync(_dir, Update(2, "completed", "parser done"));
        await tool.ExecuteAsync(_dir, Update(3, "skipped", "no README needed"));

        alerts.Should().ContainSingle().Which.Summary.Should().Contain("already revised once");
    }

    // --- what the check reads ------------------------------------------------------------------------

    [Fact]
    public void The_material_holds_the_changed_step_its_files_and_the_later_steps()
    {
        File.WriteAllText(Path.Combine(_dir, "parser.py"), "def word_count(text):\n    return len(text.split())\n");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_dir)!, "outside.txt"), "secret");
        var plan = Plan();
        var changed = Step(plan, 2);
        changed.Complete("defined word_count, not count_words");
        changed.FilesToModify.Add("../outside.txt");
        changed.FilesToModify.Add("missing.py");
        Step(plan, 4).Skip($"{PlanCoherence.BlockedPrefix} 2");

        var text = PlanCoherenceCheck.Material(plan, changed, StepStatus.Completed, PlanCoherence.Revisable(plan, changed), _dir);

        text.Should().Contain("## TASK\nA word counter".Replace("\n", Environment.NewLine))
            .And.Contain("## CHANGED STEP 2 — completed")
            .And.Contain("Output: defined word_count, not count_words")
            .And.Contain("### parser.py")
            .And.Contain("def word_count(text):")
            .And.Contain("missing.py: not found in the workspace")
            .And.Contain("../outside.txt: not found in the workspace", "a file outside the workspace is never read")
            .And.NotContain("secret")
            .And.Contain("### Step 4: CLI — skipped because the step it depends on failed")
            .And.Contain("### Step 5: Tests");
    }

    [Fact]
    public void A_large_file_is_cut_to_its_share()
    {
        File.WriteAllText(Path.Combine(_dir, "parser.py"), new string('x', PlanCoherenceCheck.MaxFileChars + 500));
        var plan = Plan();

        var text = PlanCoherenceCheck.Material(plan, Step(plan, 2), StepStatus.Completed, [], _dir);

        text.Should().Contain("… (cut)");
        text.Count(c => c == 'x').Should().Be(PlanCoherenceCheck.MaxFileChars);
    }

    [Fact]
    public void All_files_together_stay_within_their_share()
    {
        var plan = Plan();
        var changed = Step(plan, 2);
        changed.FilesToCreate = ["a.txt", "b.txt", "c.txt", "d.txt"];
        foreach (var f in changed.FilesToCreate)
            File.WriteAllText(Path.Combine(_dir, f), new string('q', 5_000));

        var text = PlanCoherenceCheck.Material(plan, changed, StepStatus.Completed, [], _dir);

        // 5k + 5k + 5k, then the last file gets the 3k left
        text.Count(c => c == 'q').Should().Be(PlanCoherenceCheck.MaxFilesChars);
        text.Should().Contain("### d.txt");
    }

    /// <summary>Answers every call with one reply, or throws.</summary>
    private sealed class Canned(string? reply) : ILlmProvider
    {
        public string? Prompt { get; private set; }
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Prompt = messages[0].GetText();
            if (reply == null)
                throw new InvalidOperationException("model down");
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = reply }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_check_asks_the_model_with_the_material_and_reads_its_verdict()
    {
        var provider = new Canned("""
            ```json
            { "affected": [ { "step": 4, "assumption": "word_count, not count_words", "title": "CLI", "description": "Call word_count" } ] }
            ```
            """);
        var projects = new List<string?>();
        var check = new PlanCoherenceCheck(project => { projects.Add(project); return provider; });
        var plan = Plan();

        var verdict = await check.CheckAsync(plan, Step(plan, 2), StepStatus.Completed, PlanCoherence.Revisable(plan, Step(plan, 2)), _dir);

        verdict!.Affected.Should().ContainSingle().Which.Step.Should().Be(4);
        projects.Should().Equal("p");
        provider.Prompt.Should().Contain("## CHANGED STEP 2").And.Contain("\"affected\"");
    }

    [Fact]
    public async Task The_checks_model_calls_count_toward_the_tasks_spend()
    {
        // Found live (TASK-028): the plan-coherence usage carried no task id, so TASK-027's per-task spend missed it
        var tracked = new Birko.AI.Resilience.Services.TrackedLlmProvider(new Canned("""{ "affected": [] }"""), null, null, null) { ProjectId = "p" };
        var check = new PlanCoherenceCheck(_ => tracked);
        var plan = Plan();

        await check.CheckAsync(plan, Step(plan, 2), StepStatus.Completed, [], _dir);

        tracked.TaskId.Should().Be("t");
    }

    [Fact]
    public async Task A_check_that_fails_is_no_verdict()
    {
        var check = new PlanCoherenceCheck(_ => new Canned(null));
        var plan = Plan();

        (await check.CheckAsync(plan, Step(plan, 2), StepStatus.Completed, [], _dir)).Should().BeNull();
    }

    // --- off unless switched on ----------------------------------------------------------------------

    private (DrakeFactory Factory, KoboldLairConfiguration Config) NewFactory(bool on)
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Planning = new PlanningConfiguration { CoherenceCheck = on },
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        };
        var repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        repo.InitializeAsync().GetAwaiter().GetResult();
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance, Options.Create(config),
            Path.Combine(_dir, "user-settings.json"));
        return (new DrakeFactory(new KoboldFactory(repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: repo), config);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_factory_hands_Drakes_the_check_only_while_it_is_switched_on(bool on)
    {
        var (factory, _) = NewFactory(on);
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        factory.CoherenceCheck = check;
        var tasksPath = Path.Combine(_dir, "tasks", "a-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(tasksPath)!);

        var drake = factory.CreateDrake(tasksPath, "a", projectId: "p");

        drake.CoherenceCheck.Should().BeSameAs(on ? check : null);
    }

    [Fact]
    public void Drakes_share_the_factorys_plan_service_and_each_builds_its_own_without_one()
    {
        // TASK-267: each Drake built its own file-only plan service, with its own save queues
        var (factory, _) = NewFactory(false);
        var tasksPath = Path.Combine(_dir, "tasks", "a-tasks.md");
        Directory.CreateDirectory(Path.GetDirectoryName(tasksPath)!);
        var alone = factory.CreateDrake(tasksPath, "a", projectId: "p").PlanService;

        var shared = new KoboldPlanService(_dir, debounceIntervalMs: 0);
        factory.PlanService = shared;
        var first = factory.CreateDrake(Path.Combine(_dir, "tasks", "b-tasks.md"), "b", projectId: "p");
        var second = factory.CreateDrake(Path.Combine(_dir, "tasks", "c-tasks.md"), "c", projectId: "p");

        alone.Should().NotBeNull().And.NotBeSameAs(shared);
        first.PlanService.Should().BeSameAs(shared);
        second.PlanService.Should().BeSameAs(shared);
    }

    [Fact]
    public async Task Drake_hands_each_Kobold_its_check()
    {
        var (factory, config) = NewFactory(true);
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[t-1] Print hello");
        var drake = new Drake(new KoboldFactory(new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db")), NullLoggerFactory.Instance, config),
            tracker, Path.Combine(_dir, "tasks", "b-tasks.md"), "ollama") { CoherenceCheck = check };

        var kobold = await drake.SummonKoboldAsync(task, "python");

        kobold!.CoherenceCheck.Should().BeSameAs(check);
    }

    /// <summary>Submits a one-step plan through create_implementation_plan, then ends.</summary>
    private sealed class Planning : ILlmProvider
    {
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(messages.Count == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        new ContentBlock
                        {
                            Type = "tool_use", Id = "plan", Name = "create_implementation_plan",
                            Input = new Dictionary<string, object>
                            {
                                ["steps"] = System.Text.Json.JsonDocument.Parse(
                                    """[{"title":"New way","description":"Do it differently","files_to_create":["new.py"]}]""").RootElement.Clone()
                            }
                        }
                    ]
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "planned" }] });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_whole_plan_revision_forgets_which_steps_the_check_revised()
    {
        // The steps are renumbered, so the old numbers would block the wrong steps
        var plan = Plan();
        plan.CoherenceRevisedSteps.AddRange([4, 5]);
        var planner = new KoboldPlannerAgent(new Planning(), new AgentOptions { WorkingDirectory = _dir, MaxIterations = 3 });

        await planner.RevisePlanAsync(plan, [], new EscalationAlert { Type = EscalationType.WrongApproach, Summary = "x" });

        plan.Steps.Select(s => s.Title).Should().Equal("Config", "New way");
        plan.CoherenceRevisedSteps.Should().BeEmpty();
    }

    /// <summary>Completes step 1 through update_plan_step, then ends.</summary>
    private sealed class CompletingProvider : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = [new ContentBlock { Type = "tool_use", Id = "u1", Name = "update_plan_step", Input = Update(1, "completed", "parser.py written") }]
                }
                : new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "done" }] });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Kobolds_plan_run_checks_with_the_check_it_was_given(bool enhanced)
    {
        var kobold = new Kobold(new CodingAgent(new CompletingProvider(), new AgentOptions { WorkingDirectory = _dir, Verbose = false }), "coding");
        kobold.AssignTask(Guid.NewGuid(), "a word counter");
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            ProjectId = "p", TaskId = "t", TaskDescription = "A word counter",
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Parser", FilesToCreate = ["parser.py"] },
                new ImplementationStep { Index = 2, Title = "CLI", Description = "use parser.py", FilesToCreate = ["cli.py"] },
            ]
        };
        var check = new FakeCheck(_ => CoherenceVerdict.Holds);
        kobold.CoherenceCheck = check;

        if (enhanced)
            await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 3);
        else
            await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        check.Calls.Should().ContainSingle().Which.Changed.Should().Be(1);
    }
}
