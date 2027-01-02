using Birko.AI.Orchestration.Models;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-125: the plan run runs on Birko's <see cref="Agent"/> with hooks instead of a copy of its loop — step
/// detection, the reflection reminder and tool-call events come from the hooks, and the run's cancellation token reaches
/// the provider and the tools.
/// </summary>
public class KoboldRunHooksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_runhooks_{Guid.NewGuid():N}");

    public KoboldRunHooksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Answers each model call from a script; records what each call was sent.</summary>
    private sealed class ScriptedProvider(Func<int, CancellationToken, Task<LlmResponse>> script) : ILlmProvider
    {
        public List<List<Message>> Requests { get; } = new();
        public List<CancellationToken> Tokens { get; } = new();
        public List<List<string>> OfferedTools { get; } = new();
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            Tokens.Add(cancellationToken);
            OfferedTools.Add(tools.Select(t => t.Name).ToList());
            return script(Requests.Count, cancellationToken);
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Writes <c>path</c> when asked and records the token it was run with.</summary>
    private sealed class TouchTool : Tool
    {
        public List<CancellationToken> Tokens { get; } = new();
        public override string Name => "touch";
        public override string Description => "test tool";
        public override object? InputSchema => new { type = "object" };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input,
            CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            if (input.TryGetValue("path", out var path))
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, path.ToString()!), "x", cancellationToken);
            return "ok";
        }
    }

    private static LlmResponse ToolUse(string name, Dictionary<string, object> input) => new()
    {
        StopReason = "tool_use",
        Content = new List<ContentBlock> { new() { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = name, Input = input } }
    };

    internal static void WrittenAnHourAgo(string path)
    {
        File.WriteAllText(path, "written before the step");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
    }

    private static LlmResponse CompleteStep(int index) =>
        ToolUse("update_plan_step", new Dictionary<string, object> { ["step_index"] = index, ["status"] = "completed" });

    private static LlmResponse Touch(string? path = null) =>
        ToolUse("touch", path == null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["path"] = path });

    private static readonly LlmResponse EndTurn = new()
    {
        StopReason = "end_turn",
        Content = new List<ContentBlock> { new() { Type = "text", Text = "done" } }
    };

    // Steps name files nobody writes during the run, so the auto-advance validation never completes them by accident. The
    // files exist from an hour before (CreateKobold writes them), so the model's own "completed" is accepted (TASK-283).
    private static ImplementationStep Step(int index, string file) =>
        new() { Index = index, Title = $"step {index}", FilesToCreate = [file] };

    private (Kobold Kobold, CodingAgent Agent, TouchTool Touch) CreateKobold(ILlmProvider provider, params ImplementationStep[] steps)
    {
        foreach (var file in steps.SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify)))
            WrittenAnHourAgo(Path.Combine(_dir, file));
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var touch = new TouchTool();
        agent.AddTool(touch);
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "work the plan");
        kobold.ImplementationPlan = new KoboldImplementationPlan { Steps = steps.ToList() };
        return (kobold, agent, touch);
    }

    [Fact]
    public async Task The_run_stops_without_another_model_call_once_update_plan_step_finishes_the_last_step()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call switch
        {
            1 => CompleteStep(1),
            2 => CompleteStep(2),
            _ => EndTurn
        }));
        var (kobold, agent, _) = CreateKobold(provider, Step(1, "never-1.txt"), Step(2, "never-2.txt"));
        var runId = Guid.NewGuid();
        var events = new RunEvents();
        using var subscription = events.Subscribe(runId, out var reader);
        kobold.SetRunEventSource(events);
        kobold.AssignRunId(runId);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(2, "step detection ends the run when the plan is done");
        kobold.Status.Should().Be(KoboldStatus.Done);
        kobold.ImplementationPlan!.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
        agent.Hooks.Should().BeNull();

        var kinds = new List<string>();
        while (reader.TryRead(out var evt))
            kinds.Add(evt.Kind + (evt is ToolCallStartedEvent s ? ":" + s.ToolName : evt is ToolCallResultEvent r ? ":" + r.ToolName : ""));
        kinds.Should().ContainInOrder(
            "run_started",
            "tool_call_started:update_plan_step", "tool_call_result:update_plan_step",
            "tool_call_started:update_plan_step", "tool_call_result:update_plan_step",
            "run_completed");
    }

    [Fact]
    public async Task A_step_whose_files_validate_is_auto_advanced_when_the_model_does_not_mark_it()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Touch("made.txt") : EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "made.txt"));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(1, "the auto-advanced step was the last one");
        var step = kobold.ImplementationPlan!.Steps[0];
        step.Status.Should().Be(StepStatus.Completed);
        step.Metrics.AutoCompleted.Should().BeTrue();
        kobold.Status.Should().Be(KoboldStatus.Done);
    }

    /// <summary>
    /// TASK-272: a step with no files has nothing to validate, so validation passed and the step was completed after its
    /// first tool turn whatever that turn returned (a failed <c>pip install</c> read as installed). Only the model's
    /// <c>update_plan_step</c> completes such a step.
    /// </summary>
    [Fact]
    public async Task A_step_with_no_files_is_not_auto_advanced_after_a_tool_turn()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call switch
        {
            1 => ToolUse("no_such_tool", new Dictionary<string, object>()), // its result is an error
            2 => Touch(),
            _ => EndTurn
        }));
        var (kobold, _, _) = CreateKobold(provider, new ImplementationStep { Index = 1, Title = "install a dependency" });

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(4, "nothing completed the step, so the run went on, and its ending turn was nudged once (TASK-288)");
        var step = kobold.ImplementationPlan!.Steps[0];
        step.Status.Should().NotBe(StepStatus.Completed);
        step.Metrics.AutoCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_step_with_no_files_completes_when_the_model_marks_it()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call switch
        {
            1 => Touch(),
            2 => CompleteStep(1),
            _ => EndTurn
        }));
        var (kobold, _, _) = CreateKobold(provider, new ImplementationStep { Index = 1, Title = "run the tests" });

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        var step = kobold.ImplementationPlan!.Steps[0];
        step.Status.Should().Be(StepStatus.Completed);
        step.Metrics.AutoCompleted.Should().BeFalse();
        kobold.Status.Should().Be(KoboldStatus.Done);
    }

    [Fact]
    public async Task The_reflection_reminder_is_sent_every_CheckpointInterval_iterations_of_one_step()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call < 4 ? Touch() : EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never.txt"));
        kobold.CheckpointInterval = 3;

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        static bool EndsWithReminder(List<Message> request) =>
            request[^1].Role == "user" && request[^1].Content is string text && text.Contains("REFLECTION REQUIRED");
        provider.Requests.Select(EndsWithReminder).Should().Equal(false, false, true, false, false); // the last: the open-steps nudge (TASK-288)
    }

    [Fact]
    public async Task The_run_cancellation_token_reaches_the_provider_and_the_tools()
    {
        using var cts = new CancellationTokenSource();
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Touch() : EndTurn));
        var (kobold, _, touch) = CreateKobold(provider, Step(1, "never.txt"));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10, cancellationToken: cts.Token);

        // The run passes its own token, linked to the caller's (it can stop itself after a question, TASK-021);
        // the caller's cancellation reaching it is Cancelling_during_a_model_call_ends_the_run_gracefully_...
        var runToken = provider.Tokens.Should().NotBeEmpty().And.Subject.First();
        runToken.CanBeCanceled.Should().BeTrue();
        provider.Tokens.Should().OnlyContain(t => t == runToken);
        touch.Tokens.Should().ContainSingle().Which.Should().Be(runToken);
    }

    [Fact]
    public async Task Cancelling_during_a_model_call_ends_the_run_gracefully_and_keeps_the_Kobold_Working()
    {
        using var cts = new CancellationTokenSource();
        var provider = new ScriptedProvider(async (call, token) =>
        {
            if (call == 1) return Touch();
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token); // a model call in flight when shutdown begins
            return EndTurn;
        });
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never.txt"));

        var messages = await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10, cancellationToken: cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        kobold.Status.Should().Be(KoboldStatus.Working, "a shutdown is not a failure; the plan resumes on restart");
        messages.Should().HaveCount(3, "prompt, tool_use, tool_result: the conversation up to the cancelled call");
        messages[^1].Role.Should().Be("user", "a resumable checkpoint ends in a user turn");
    }

    [Fact]
    public async Task Cancelling_a_planless_run_keeps_the_Kobold_Working_rather_than_Done()
    {
        using var cts = new CancellationTokenSource();
        var provider = new ScriptedProvider(async (_, token) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return EndTurn;
        });
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "no plan");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 4, cancellationToken: cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        kobold.Status.Should().Be(KoboldStatus.Working);
        agent.Hooks.Should().BeNull();
    }

    // --- how the run's end is reported (TASK-191) ------------------------------------------------------

    private static (string Level, string Text)? Ending(Kobold kobold, bool cancelled) =>
        DraCode.KoboldLair.Orchestrators.Drake.RunEndMessage(kobold, "task-191", "proj", "work the plan", parked: false,
            cancelled: cancelled);

    [Fact]
    public async Task A_run_stopped_by_a_shutdown_is_reported_as_stopped_not_as_its_iteration_limit()
    {
        using var cts = new CancellationTokenSource();
        var provider = new ScriptedProvider(async (call, token) =>
        {
            if (call == 1) return Touch();
            cts.Cancel(); // the server stops while a model call is in flight
            await Task.Delay(Timeout.Infinite, token);
            return EndTurn;
        });
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never.txt"), Step(2, "nor.txt"));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10, cancellationToken: cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var ending = Ending(kobold, cancelled: cts.IsCancellationRequested);
        ending.Should().NotBeNull();
        ending!.Value.Text.Should().NotContain("iteration limit");
        ending.Value.Text.Should().Contain("stopped").And.Contain("shutting down").And.Contain("0/2 steps done");
        ending.Value.Level.Should().Be("info", "a shutdown is expected, not a warning about the task");
    }

    [Fact]
    public async Task A_run_that_used_up_its_iterations_still_reports_the_iteration_limit()
    {
        var provider = new ScriptedProvider((_, _) => Task.FromResult(Touch()));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never.txt"), Step(2, "nor.txt"));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2, cancellationToken: CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        kobold.Status.Should().Be(KoboldStatus.Working);
        var ending = Ending(kobold, cancelled: false);
        ending.Should().NotBeNull();
        ending!.Value.Level.Should().Be("warning");
        ending.Value.Text.Should().Contain("reached iteration limit").And.Contain("0/2 steps done");
    }

    // --- ask_human (TASK-021) ---------------------------------------------------------------------

    private static LlmResponse AskThenTouch() => new()
    {
        StopReason = "tool_use",
        Content = new List<ContentBlock>
        {
            new() { Type = "tool_use", Id = "ask-1", Name = "ask_human",
                Input = new Dictionary<string, object> { ["question"] = "Which database?", ["recommended"] = "SQLite", ["recommended_because"] = "simplest" } },
            new() { Type = "tool_use", Id = "touch-1", Name = "touch",
                Input = new Dictionary<string, object> { ["path"] = "after-ask.txt" } }
        }
    };

    [Fact]
    public async Task Asking_ends_the_run_after_the_turn_with_the_question_and_its_result_saved()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? AskThenTouch() : EndTurn));
        var (kobold, _, touch) = CreateKobold(provider, Step(1, "never-1.txt"));
        kobold.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(true, "dec-1", null));

        // No cancellation is passed in: the run stops itself, so a later run of the task cannot be cancelled by this one
        var conversation = await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(1, "the run stops before the next model call");
        touch.Tokens.Should().HaveCount(1, "a later call in the same turn still runs");
        var last = System.Text.Json.JsonSerializer.Serialize(conversation[^1]);
        last.Should().Contain("ask-1").And.Contain("dec-1", "the saved conversation ends with the question's result");
        kobold.Status.Should().Be(KoboldStatus.Working);
        kobold.ImplementationPlan!.Steps[0].Status.Should().NotBe(StepStatus.Completed);
    }

    [Fact]
    public async Task A_refused_question_does_not_end_the_run()
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? AskThenTouch() : EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never-1.txt"));
        kobold.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(false, null, "limit reached"));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(3, "the model hears 'not asked' and goes on, and its ending turn is nudged once (TASK-288)");
    }

    [Fact]
    public async Task A_run_without_a_plan_is_not_offered_ask_human()
    {
        var provider = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (kobold, _, _) = CreateKobold(provider);
        kobold.ImplementationPlan = null;
        kobold.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(true, "dec-1", null));

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2);

        provider.OfferedTools.Should().OnlyContain(names => !names.Contains("ask_human"));
    }

    [Fact]
    public async Task A_plan_run_is_offered_ask_human_only_when_Drake_wired_it()
    {
        var withAsk = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (asking, _, _) = CreateKobold(withAsk, Step(1, "never-1.txt"));
        asking.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(true, "dec-1", null));
        await asking.StartWorkingWithPlanAsync(planService: null, maxIterations: 1);

        var without = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (silent, _, _) = CreateKobold(without, Step(1, "never-1.txt"));
        await silent.StartWorkingWithPlanAsync(planService: null, maxIterations: 1);

        withAsk.OfferedTools[0].Should().Contain("ask_human");
        without.OfferedTools[0].Should().NotContain("ask_human");
    }

    // --- answers on resume (TASK-022) -------------------------------------------------------------

    private const string AnswerProject = "proj-answers";

    /// <summary>A real plan service on the temp dir, so an asking run leaves a checkpoint the next run resumes.</summary>
    private KoboldPlanService PlanService()
    {
        var projects = new ProjectRepository(_dir);
        if (projects.GetById(AnswerProject) == null)
            projects.Add(new Project { Id = AnswerProject, Name = "answers", OwnerId = "o", Paths = { Output = _dir } });
        return new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
    }

    private (Kobold Kobold, TouchTool Touch) PlannedKobold(ILlmProvider provider, KoboldImplementationPlan plan, Guid taskId,
        params HumanAnswer[] answers)
    {
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var touch = new TouchTool();
        agent.AddTool(touch);
        foreach (var file in plan.Steps.SelectMany(s => s.FilesToCreate.Concat(s.FilesToModify)))
            WrittenAnHourAgo(Path.Combine(_dir, file)); // so the model's "completed" is accepted (TASK-283)
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(taskId, "work the plan", AnswerProject);
        kobold.ImplementationPlan = plan;
        kobold.HumanAnswers = answers;
        var asked = 0;
        kobold.OnAskHuman = (_, _) => Task.FromResult(new AskHumanOutcome(true, $"dec-{++asked}", null));
        return (kobold, touch);
    }

    private static async Task<(KoboldImplementationPlan Plan, Guid TaskId)> SavedPlan(KoboldPlanService plans)
    {
        var taskId = Guid.NewGuid();
        var plan = new KoboldImplementationPlan
        {
            ProjectId = AnswerProject, TaskId = taskId.ToString(), TaskDescription = "work the plan",
            Steps = [Step(1, "never-1.txt"), Step(2, "never-2.txt")]
        };
        await plans.SavePlanAsync(plan);
        return (plan, taskId);
    }

    private static LlmResponse Ask(string id, string question, params string[] options) => new()
    {
        StopReason = "tool_use",
        Content = new List<ContentBlock>
        {
            new() { Type = "tool_use", Id = id, Name = "ask_human",
                Input = new Dictionary<string, object> { ["question"] = question, ["options"] = options,
                    ["recommended"] = options.Length > 0 ? options[0] : "my guess", ["recommended_because"] = "simplest" } }
        }
    };

    private static HumanAnswer Answered(string id, string question, string answer) =>
        new(id, PendingDecisionSource.AskHuman, question, null, null, answer, false, null);

    private static string Json(IEnumerable<Message> messages) => System.Text.Json.JsonSerializer.Serialize(messages);

    private static int Count(string text, string part) =>
        (text.Length - text.Replace(part, "").Length) / part.Length;

    /// <summary>Run 1 asks on step 1 and stops, leaving its checkpoint.</summary>
    private async Task<(KoboldImplementationPlan Plan, Guid TaskId)> AskedOnTheFirstStep(KoboldPlanService plans)
    {
        var (plan, taskId) = await SavedPlan(plans);
        var asking = new ScriptedProvider((call, _) => Task.FromResult(
            call == 1 ? Ask("ask-1", "Which database?", "sqlite", "postgres") : EndTurn));
        var (first, _) = PlannedKobold(asking, plan, taskId);
        await first.StartWorkingWithPlanAsync(plans, maxIterations: 10);
        asking.Requests.Should().HaveCount(1);
        plan.CurrentStepIndex.Should().Be(0, "the question was asked on the first step");
        return (plan, taskId);
    }

    [Fact]
    public async Task A_Kobold_that_asked_resumes_its_conversation_with_the_answer_and_acts_on_the_chosen_option()
    {
        var plans = PlanService();
        var (plan, taskId) = await AskedOnTheFirstStep(plans);

        ScriptedProvider? resumed = null;
        resumed = new ScriptedProvider((call, _) => Task.FromResult(call switch
        {
            1 => Touch(Json(resumed!.Requests[0]).Contains("Their answer: postgres") ? "postgres.txt" : "sqlite.txt"),
            _ => EndTurn
        }));
        var (second, _) = PlannedKobold(resumed, plan, taskId, Answered("dec-1", "Which database?", "postgres"));
        await second.StartWorkingWithPlanAsync(plans, maxIterations: 10);

        var request = resumed.Requests[0];
        Count(Json(request), "ask-1").Should().Be(2, "the restored question and its one result, no second result");
        var last = request[^1];
        last.Role.Should().Be("user");
        var text = last.Content.Should().BeOfType<string>().Subject;
        text.Should().StartWith(HumanAnswer.TagFor("dec-1")).And.Contain("A person answered").And.Contain("postgres")
            .And.Contain("Your task was paused for a person's decision").And.NotContain("server was restarted");
        File.Exists(Path.Combine(_dir, "postgres.txt")).Should().BeTrue("the next action reflects the chosen option");
        File.Exists(Path.Combine(_dir, "sqlite.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task Without_an_answer_a_run_stopped_on_the_first_step_starts_fresh()
    {
        var plans = PlanService();
        var (plan, taskId) = await AskedOnTheFirstStep(plans);

        var rerun = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (again, _) = PlannedKobold(rerun, plan, taskId);
        await again.StartWorkingWithPlanAsync(plans, maxIterations: 1);

        rerun.Requests[0].Should().ContainSingle("only the first step resumes a conversation, and only for an answer");
    }

    [Fact]
    public async Task A_timed_out_question_resumes_with_no_answer_rather_than_one()
    {
        var plans = PlanService();
        var (plan, taskId) = await AskedOnTheFirstStep(plans);

        var resumed = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (second, _) = PlannedKobold(resumed, plan, taskId,
            new HumanAnswer("dec-1", PendingDecisionSource.AskHuman, "Which database?", null, null, null, true, null));
        await second.StartWorkingWithPlanAsync(plans, maxIterations: 1);

        var text = (string)resumed.Requests[0][^1].Content!;
        text.Should().Contain(HumanAnswer.TagFor("dec-1")).And.Contain("no answer, timed out").And.NotContain("Their answer");
    }

    [Fact]
    public async Task An_answer_already_in_the_restored_conversation_is_not_delivered_again()
    {
        var plans = PlanService();
        var (plan, taskId) = await AskedOnTheFirstStep(plans);
        var first = Answered("dec-1", "Which database?", "postgres");

        // Run 2 hears dec-1, then asks a second question and stops, saving a checkpoint that holds dec-1's message
        var asksAgain = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Ask("ask-2", "Which port?") : EndTurn));
        var (second, _) = PlannedKobold(asksAgain, plan, taskId, first);
        await second.StartWorkingWithPlanAsync(plans, maxIterations: 10);
        asksAgain.Requests.Should().HaveCount(1);

        var resumed = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (third, _) = PlannedKobold(resumed, plan, taskId, first, Answered("dec-2", "Which port?", "5432"));
        await third.StartWorkingWithPlanAsync(plans, maxIterations: 1);

        var sent = Json(resumed.Requests[0]);
        Count(sent, "decision dec-1]").Should().Be(1, "dec-1 is in the restored conversation already");
        Count(sent, "decision dec-2]").Should().Be(1);
        ((string)resumed.Requests[0][^1].Content!).Should().NotContain("decision dec-1]");
    }

    [Fact]
    public async Task A_fresh_plan_runs_first_prompt_carries_every_answer()
    {
        var provider = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never-1.txt"));
        kobold.HumanAnswers = [Answered("dec-1", "Which database?", "postgres")];

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 1);

        Json(provider.Requests[0]).Should().Contain("decision dec-1]").And.Contain("Their answer: postgres");
    }

    // --- a question as the run ends some other way (TASK-171, FEATURE-028 D10, D11) ---------------

    private static LlmResponse AskAndCompleteStep(string id, int step) => new()
    {
        StopReason = "tool_use",
        Content = new List<ContentBlock>
        {
            new() { Type = "tool_use", Id = id, Name = "ask_human",
                Input = new Dictionary<string, object> { ["question"] = "Which database?", ["options"] = new[] { "sqlite", "postgres" },
                    ["recommended"] = "sqlite", ["recommended_because"] = "simplest" } },
            new() { Type = "tool_use", Id = $"done-{id}", Name = "update_plan_step",
                Input = new Dictionary<string, object> { ["step_index"] = step, ["status"] = "completed" } }
        }
    };

    private static async Task<(KoboldImplementationPlan Plan, Guid TaskId)> SavedOneStepPlan(KoboldPlanService plans)
    {
        var taskId = Guid.NewGuid();
        var plan = new KoboldImplementationPlan
        {
            ProjectId = AnswerProject, TaskId = taskId.ToString(), TaskDescription = "work the plan",
            Steps = [Step(1, "never-1.txt")]
        };
        await plans.SavePlanAsync(plan);
        return (plan, taskId);
    }

    [Fact]
    public async Task A_question_in_the_turn_that_finishes_the_plan_stops_the_run_as_parked_and_the_finished_plan_resumes()
    {
        var plans = PlanService();
        var (plan, taskId) = await SavedOneStepPlan(plans);
        var asking = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? AskAndCompleteStep("ask-1", 1) : EndTurn));
        var (first, _) = PlannedKobold(asking, plan, taskId);

        await first.StartWorkingWithPlanAsync(plans, maxIterations: 10);

        asking.Requests.Should().HaveCount(1);
        first.Status.Should().Be(KoboldStatus.Working, "the task waits on a person, so the run is not Done");
        var stored = (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!;
        stored.Status.Should().NotBe(PlanStatus.Completed, "the question wins over the plan's end");
        stored.Steps[0].Status.Should().Be(StepStatus.Completed, "the step finished in that turn stays finished");

        var resumed = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (second, _) = PlannedKobold(resumed, stored, taskId, Answered("dec-1", "Which database?", "postgres"));
        await second.StartWorkingWithPlanAsync(plans, maxIterations: 10);

        var request = Json(resumed.Requests[0]);
        request.Should().Contain("ask-1", "the run resumes the conversation that asked").And.Contain("postgres");
        second.ImplementationPlan!.Steps[0].Status.Should().Be(StepStatus.Completed, "a finished plan is not restarted from step 1");
        second.ImplementationPlan.CurrentStepIndex.Should().Be(1);
        second.Status.Should().Be(KoboldStatus.Done, "with every step done and the answer heard, the run finishes");
    }

    [Fact]
    public async Task A_question_on_the_runs_last_iteration_saves_the_conversation_that_asked()
    {
        var plans = PlanService();
        var (plan, taskId) = await SavedOneStepPlan(plans);
        var asking = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Ask("ask-1", "Which database?", "sqlite", "postgres") : EndTurn));
        var (first, _) = PlannedKobold(asking, plan, taskId);
        first.Agent.Options.MaxIterationsPerStep = 1;

        await first.StartWorkingWithPlanAsync(plans, maxIterations: 1);

        asking.Requests.Should().HaveCount(1, "the question used the run's only iteration");
        first.Status.Should().Be(KoboldStatus.Working);
        var checkpoint = await plans.LoadConversationCheckpointAsync(AnswerProject, taskId.ToString());
        checkpoint.Should().NotBeNull("the conversation ending in the question is saved, as for any question");
        checkpoint!.Conversation.Should().Contain("ask-1");
    }

    [Fact]
    public async Task A_run_stops_at_its_turn_boundary_once_another_Kobold_parked_its_task()
    {
        var parked = false;
        var provider = new ScriptedProvider((call, _) =>
        {
            parked = true; // a sibling asked while this model call ran
            return Task.FromResult(call <= 2 ? Touch() : EndTurn);
        });
        var (kobold, _, touch) = CreateKobold(provider, Step(1, "never-1.txt"));
        kobold.IsTaskParked = () => parked;

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(1, "the turn in flight finishes, and no further model call is made");
        touch.Tokens.Should().HaveCount(1);
        kobold.Status.Should().Be(KoboldStatus.Working);
        kobold.HasError.Should().BeFalse("stopping for a person is not a failure");
    }

    [Fact]
    public async Task In_parallel_batches_the_asker_keeps_its_log_entry_and_checkpoint_and_the_sibling_its_finished_step()
    {
        var plans = PlanService();
        var (_, taskId) = await SavedPlan(plans);
        // Each batch loads its own copy, as Drake does, before either runs
        var askerCopy = (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!;
        var siblingCopy = (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!;

        var asking = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Ask("ask-1", "Which database?", "sqlite", "postgres") : EndTurn));
        var (asker, _) = PlannedKobold(asking, askerCopy, taskId);
        asker.SetAssignedStepIndices([1]);
        await asker.StartWorkingWithPlanAsync(plans, maxIterations: 10);

        ScriptedProvider? working = null;
        working = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? CompleteStep(1) : Touch()));
        var (sibling, _) = PlannedKobold(working, siblingCopy, taskId);
        sibling.SetAssignedStepIndices([0]);
        sibling.IsTaskParked = () => working!.Requests.Count >= 1;
        await sibling.StartWorkingWithPlanAsync(plans, maxIterations: 10);

        working.Requests.Should().HaveCount(1, "the sibling stops at its turn boundary once the task is parked");
        var stored = (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!;
        stored.Steps[0].Status.Should().Be(StepStatus.Completed, "the sibling's finished step is kept");
        stored.ExecutionLog.Should().Contain(e => e.Message.Contains("ask_human"), "the asker's log entry is kept");
        var checkpoint = (await plans.LoadConversationCheckpointAsync(AnswerProject, taskId.ToString()))!;
        checkpoint.Conversation.Should().Contain("ask-1", "only the asker keeps the checkpoint");
        checkpoint.BatchSteps.Should().Equal(1);

        var answer = Answered("dec-1", "Which database?", "postgres");
        var otherBatch = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (other, _) = PlannedKobold(otherBatch, (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!, taskId, answer);
        other.SetAssignedStepIndices([0]);
        await other.StartWorkingWithPlanAsync(plans, maxIterations: 1);
        Json(otherBatch.Requests[0]).Should().NotContain("ask-1", "a batch working other steps starts fresh, with the answer")
            .And.Contain("postgres");

        var askersBatch = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (again, _) = PlannedKobold(askersBatch, (await plans.LoadPlanAsync(AnswerProject, taskId.ToString()))!, taskId, answer);
        again.SetAssignedStepIndices([1]);
        await again.StartWorkingWithPlanAsync(plans, maxIterations: 1);
        Json(askersBatch.Requests[0]).Should().Contain("ask-1", "the asking batch resumes the conversation that asked");
    }

    // --- a parallel batch tracks its own steps (TASK-402) ------------------------------------------

    /// <summary>A batch holding steps 2 and 4 of four, its siblings' read as Pending in its copy.</summary>
    private (Kobold Kobold, ScriptedProvider Provider) Batch(params LlmResponse[] replies)
    {
        var provider = new ScriptedProvider((call, _) => Task.FromResult(call <= replies.Length ? replies[call - 1] : EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "s1.txt"), Step(2, "s2.txt"), Step(3, "s3.txt"), Step(4, "s4.txt"));
        kobold.SetAssignedStepIndices([1, 3]);
        return (kobold, provider);
    }

    [Fact]
    public async Task A_batch_works_its_own_steps_and_stops_once_they_are_done()
    {
        var (kobold, provider) = Batch(CompleteStep(2), CompleteStep(4), Touch());

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(2, "its own steps are done, whatever its copy says of its siblings'");
        kobold.ImplementationPlan!.Steps.Select(s => s.Status).Should().Equal(
            StepStatus.Pending, StepStatus.Completed, StepStatus.Pending, StepStatus.Completed);
        kobold.ImplementationPlan.Steps[3].StartedAt.Should().NotBeNull("the batch moved on to its next own step");
        Json(provider.Requests[1]).Should().Contain("Next step: Step 4");
    }

    [Fact]
    public async Task A_batch_is_reminded_of_its_own_step()
    {
        var (kobold, provider) = Batch(Touch(), Touch(), Touch());
        kobold.CheckpointInterval = 2;

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        Json(provider.Requests[2]).Should().Contain("iterations on step 2").And.NotContain("iterations on step 1");
    }

    [Fact]
    public async Task A_batch_never_completes_a_siblings_step()
    {
        // The sibling writes its file meanwhile: the files of its step validate in this batch's copy too
        var (kobold, provider) = Batch(
            ToolUse("touch", new Dictionary<string, object> { ["path"] = "s1.txt" }), CompleteStep(1), Touch());

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        kobold.ImplementationPlan!.Steps[0].Status.Should().Be(StepStatus.Pending);
        Json(provider.Requests[2]).Should().Contain("Step 1 is worked by another batch of this plan. Yours: 2, 4.");
    }

    // --- a resolved escalation's note (TASK-026, FEATURE-032 D2) ----------------------------------

    private static ResolutionNote Note(string id, string text = "your plan was revised") =>
        new() { EscalationId = id, Text = $"{EscalationResolutionNote.TagFor(id)} {text}" };

    [Fact]
    public async Task A_note_queued_during_a_run_is_heard_before_the_next_model_call_and_the_step_count_follows_the_revised_plan()
    {
        Kobold kobold = null!;
        var note = Note("esc-live", "Drake revised your plan; do not retry fetch()");
        var provider = new ScriptedProvider((call, _) =>
        {
            if (call == 1)
            {
                // What Drake does on WrongApproach while the run goes on: the live plan is revised in place, then the note
                var plan = kobold.ImplementationPlan!;
                plan.Steps = [new ImplementationStep { Index = 1, Title = "step 1", Status = StepStatus.Completed },
                              new ImplementationStep { Index = 2, Title = "use the proxy", FilesToCreate = ["never-2.txt"] }];
                plan.CurrentStepIndex = 1;
                kobold.PlanRevised(note.Text);
            }
            return Task.FromResult(call < 4 ? Touch() : EndTurn);
        });
        (kobold, _, _) = CreateKobold(provider, Step(1, "never-1.txt"), Step(2, "never-2.txt"));
        kobold.CheckpointInterval = 2;

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        ((string)provider.Requests[1][^1].Content!).Should().Be(note.Text, "the note is the last thing before the next call");
        Count(Json(provider.Requests[^1]), "esc-live]").Should().Be(1, "it is heard once");
        kobold.QueuedResolutionNotes.Should().BeEmpty();
        var reminders = provider.Requests.Select(r => r[^1].Content as string ?? "").Where(t => t.Contains("REFLECTION REQUIRED")).ToList();
        reminders.Should().NotBeEmpty().And.OnlyContain(t => t.Contains("on step 2: 'use the proxy'"),
            "the hooks follow the revised plan's step, counting its iterations afresh");
    }

    [Fact]
    public async Task A_fresh_run_hears_every_note_stored_on_its_plan_in_its_first_prompt()
    {
        var provider = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (kobold, _, _) = CreateKobold(provider, Step(1, "never-1.txt"));
        kobold.ImplementationPlan!.ResolutionNotes = [Note("esc-a"), Note("esc-b")];

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 1);

        var sent = Json(provider.Requests[0]);
        Count(sent, "esc-a]").Should().Be(1);
        Count(sent, "esc-b]").Should().Be(1);
    }

    [Fact]
    public async Task On_resume_a_note_the_restored_conversation_lacks_is_heard_and_one_it_holds_is_not_repeated()
    {
        var plans = PlanService();
        var (plan, taskId) = await SavedPlan(plans);
        plan.ResolutionNotes = [Note("esc-old")];

        // Run 1 hears esc-old in its first prompt, then asks and stops: its checkpoint holds esc-old
        var asking = new ScriptedProvider((call, _) => Task.FromResult(call == 1 ? Ask("ask-1", "Which database?", "sqlite", "postgres") : EndTurn));
        var (first, _) = PlannedKobold(asking, plan, taskId);
        await first.StartWorkingWithPlanAsync(plans, maxIterations: 10);
        Json(asking.Requests[0]).Should().Contain("esc-old]");

        // Meanwhile Drake revised the saved plan again
        plan.ResolutionNotes.Add(Note("esc-new", "the second revision"));

        var resumed = new ScriptedProvider((_, _) => Task.FromResult(EndTurn));
        var (second, _) = PlannedKobold(resumed, plan, taskId, Answered("dec-1", "Which database?", "postgres"));
        await second.StartWorkingWithPlanAsync(plans, maxIterations: 1);

        var sent = Json(resumed.Requests[0]);
        Count(sent, "esc-old]").Should().Be(1, "the restored conversation already holds it");
        var last = (string)resumed.Requests[0][^1].Content!;
        last.Should().Contain("esc-new]").And.Contain("the second revision").And.Contain(HumanAnswer.TagFor("dec-1"));
    }
}
