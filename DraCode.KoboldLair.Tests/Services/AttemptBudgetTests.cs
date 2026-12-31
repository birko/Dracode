using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-288 (CR-12, CR-13, CR-14): every automatic attempt at a task counts on one stored budget,
/// <see cref="TaskRecord.AutomaticAttempts"/>. Before, a fix task finishing cleared the retries and reopens (CR-12), plan
/// revisions and refinements were never counted and a split part could split again (CR-13), and orphan recovery reran an
/// unfinished task with no count (CR-14), so each loop could go on for ever. At <c>MaxAutomaticAttempts</c> the task goes
/// to a person on a card listing what was tried, or fails for good where no card can be raised; only a person clears it.
/// A plan run whose turn ended with steps open is nudged once before it ends unfinished.
/// </summary>
public class AttemptBudgetTests : IAsyncLifetime
{
    private const int Limit = 3;
    private const string ProjectId = "proj-budget";
    private string _dir = null!;
    private SqlProjectRepository _projects = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_budget_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in.");
        var db = Path.Combine(_dir, "koboldlair.db");
        _projects = new SqlProjectRepository(db);
        await _projects.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();
        _kobolds = new KoboldFactory(_projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private (Drake Drake, TaskTracker Tracker) NewDrake(bool withDecisions = true)
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
            projectId: ProjectId, pendingDecisions: withDecisions ? _decisions : null,
            acceptance: new VerificationConfiguration { MaxAutomaticAttempts = Limit });
        return (drake, tracker);
    }

    private Task<PendingDecision?> OpenCard(TaskRecord task) => _decisions.GetUnresolvedForTaskAsync(task.Id);

    // --- CR-12: fix rounds ---------------------------------------------------------------------------

    private static async Task FinishAFixAsync(Drake drake, TaskTracker tracker, TaskRecord failed)
    {
        tracker.UpdateTask(failed, TaskStatus.Failed, "python");
        failed.ErrorMessage = "Permanent: syntax error";
        var fix = await drake.FileFixTaskAsync(failed, "failure", "it keeps failing");
        fix.Should().NotBeNull();
        await Task.Delay(5); // the fix finishes after the failure, as the reopen requires
        tracker.UpdateTask(fix!, TaskStatus.Done, "python");
    }

    [Fact]
    public async Task Fix_rounds_end_at_the_limit_on_a_card_and_a_finished_fix_does_not_clear_the_count()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");

        for (var round = 1; round <= Limit; round++)
        {
            await FinishAFixAsync(drake, tracker, task);
            await drake.ReopenFixedTasksAsync();
            task.Status.Should().Be(TaskStatus.Unassigned, $"round {round} is within the budget");
            task.AutomaticAttempts.Should().Be(round, "a finished fix counts and clears nothing of the count");
        }

        await FinishAFixAsync(drake, tracker, task);
        await drake.ReopenFixedTasksAsync();

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "the next round would pass the limit");
        var card = await OpenCard(task);
        card.Should().NotBeNull();
        Drake.IsAttemptBudgetCard(card!).Should().BeTrue();
        card!.Question.Should().Contain($"was tried {Limit} times").And.Contain("rerun after its fix task was done");
        tracker.GetAllTasks().Count(t => t.FixesTaskId == task.Id && t.Status != TaskStatus.Done).Should().Be(0);
    }

    [Fact]
    public async Task Without_a_decision_store_the_task_fails_for_good_and_recovery_files_no_fix_for_it()
    {
        var (drake, tracker) = NewDrake(withDecisions: false);
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;

        await FinishAFixAsync(drake, tracker, task);
        await drake.ReopenFixedTasksAsync();

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().StartWith(ErrorClassifier.AttemptsSpentPrefix);
        FailureRecoveryJob.IsPermanent(task).Should().BeTrue("recovery never retries it");
        FailureRecoveryJob.GaveUpReason(task, 5).Should().BeNull("nothing more is filed for it");

        await drake.ReopenFixedTasksAsync();
        task.Status.Should().Be(TaskStatus.Failed, "the finished fix does not send it back again");
    }

    // --- CR-14: reruns after an incomplete run -------------------------------------------------------

    [Fact]
    public async Task Reruns_of_an_unfinished_task_end_at_the_limit()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");

        for (var run = 1; run <= Limit; run++)
        {
            tracker.UpdateTask(task, TaskStatus.Working, "python"); // a run that ended with steps open
            await drake.RecoverOrphanedTasksAsync();
            task.Status.Should().Be(TaskStatus.Unassigned);
            task.AutomaticAttempts.Should().Be(run);
        }

        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.RecoverOrphanedTasksAsync();

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await OpenCard(task))!.Question.Should().Contain("rerun after its run ended unfinished");
    }

    // --- the card's answers --------------------------------------------------------------------------

    [Fact]
    public async Task Instructions_on_the_card_clear_the_count_and_run_the_task_again()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.RecoverOrphanedTasksAsync();
        var card = (await OpenCard(task))!;

        (await drake.ResolvePendingDecisionAsync(card.Id, "Use SQLite, not Postgres")).Should().Be(DecisionAnswerResult.Resolved);

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AutomaticAttempts.Should().Be(0, "a person let it go on");
    }

    [Fact]
    public async Task Handle_it_automatically_on_the_card_fails_the_task_for_good()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.RecoverOrphanedTasksAsync();
        var card = (await OpenCard(task))!;

        await drake.ResolvePendingDecisionAsync(card.Id, PendingDecisionNotification.HandleAutomatically);

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().StartWith(ErrorClassifier.AttemptsSpentPrefix);
        FailureRecoveryJob.GaveUpReason(task, 5).Should().BeNull();
    }

    // --- CR-13: revisions and refinements ------------------------------------------------------------

    private sealed class CannedProvider(string reply) : ILlmProvider
    {
        public int Calls { get; private set; }
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private CannedProvider GiveWyvern(Drake drake, string reply)
    {
        var provider = new CannedProvider(reply);
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        drake.SetWyvern(new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, options), "canned",
            new Dictionary<string, string>(), options, _dir));
        return provider;
    }

    private static EscalationAlert Alert(EscalationType type, TaskRecord task) => new()
    {
        ProjectId = ProjectId, TaskId = task.Id, Type = type, Summary = "Kobold requested escalation: too much at once"
    };

    [Fact]
    public async Task Refinements_count_and_at_the_limit_go_to_a_person_before_Wyvern_is_asked()
    {
        var (drake, tracker) = NewDrake();
        var wyvern = GiveWyvern(drake, """{ "action": "revise", "reason": "too big", "revised": "Build the store, smaller" }""");
        var task = tracker.AddTask("[api-1] Build the store");

        for (var round = 1; round <= Limit; round++)
        {
            tracker.UpdateTask(task, TaskStatus.Working, "python");
            await drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, task));
            task.Status.Should().Be(TaskStatus.Unassigned);
            task.AutomaticAttempts.Should().Be(round);
        }
        var asked = wyvern.Calls;

        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, task));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        wyvern.Calls.Should().Be(asked, "no model is asked for a change the budget no longer allows");
        (await OpenCard(task))!.Question.Should().Contain("refined by Wyvern");
    }

    [Fact]
    public async Task A_plan_revision_past_the_limit_goes_to_a_person()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;
        tracker.UpdateTask(task, TaskStatus.Working, "python");

        await drake.HandleEscalationAsync(Alert(EscalationType.WrongApproach, task));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        Drake.IsAttemptBudgetCard((await OpenCard(task))!).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_escalation_card_settled_automatically_past_the_limit_becomes_the_budget_card(bool timesOut)
    {
        var (drake, tracker) = NewDrake();
        var wyvern = GiveWyvern(drake, """{ "action": "revise", "reason": "too big", "revised": "Build the store, smaller" }""");
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, task), EscalationDisposition.HumanDecisionRequired);
        var escalation = (await OpenCard(task))!;

        if (timesOut)
        {
            escalation.Timeout.Should().BeNull();
            await ReplaceWithTimeoutAsync(drake, task, escalation);
        }
        else
        {
            await drake.ResolvePendingDecisionAsync(escalation.Id, PendingDecisionNotification.HandleAutomatically);
        }

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "it is not run again on its own");
        Drake.IsAttemptBudgetCard((await OpenCard(task))!).Should().BeTrue();
        wyvern.Calls.Should().Be(0);
        await drake.ReconcilePendingDecisionsAsync();
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
    }

    /// <summary>Settles the open card, parks the task on the same escalation with a timeout, and lets it pass.</summary>
    private async Task ReplaceWithTimeoutAsync(Drake drake, TaskRecord task, PendingDecision escalation)
    {
        await _decisions.ResolveAsync(escalation.Id, PendingDecisionResolution.Answered, "x", DateTime.UtcNow);
        var timed = new PendingDecision
        {
            Disposition = EscalationDisposition.HumanDecisionRequired, Source = PendingDecisionSource.Escalation,
            Question = escalation.Question, Escalation = escalation.Escalation, Timeout = TimeSpan.FromMinutes(5)
        };
        (await drake.ParkTaskAsync(task, timed, replaceSettled: true)).Should().BeTrue();
        (await drake.ExpirePendingDecisionsAsync(timed.CreatedAt.AddHours(1))).Should().Be(1);
    }

    [Theory]
    [InlineData(TaskStatus.Cancelled)]
    [InlineData(TaskStatus.Done)]
    public async Task A_cancelled_or_finished_task_is_not_given_up_on(TaskStatus status)
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        tracker.UpdateTask(task, status, "python");

        await drake.GiveUpAttemptsAsync(task, "another rerun");

        task.Status.Should().Be(status);
    }

    [Fact]
    public async Task A_task_waiting_on_an_open_card_is_not_given_up_on()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        await drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, task), EscalationDisposition.HumanDecisionRequired);
        var open = (await OpenCard(task))!;

        await drake.GiveUpAttemptsAsync(task, "another rerun");

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await OpenCard(task))!.Id.Should().Be(open.Id);
    }

    [Fact]
    public async Task A_task_a_person_stopped_for_good_stays_failed_when_an_earlier_fix_finishes()
    {
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;
        tracker.UpdateTask(task, TaskStatus.Working, "python");
        var fix = (await drake.FileFixTaskAsync(task, "monitor-stalled", "it stalls"))!;
        await drake.RecoverOrphanedTasksAsync();
        await drake.ResolvePendingDecisionAsync((await OpenCard(task))!.Id, PendingDecisionNotification.HandleAutomatically);
        await Task.Delay(5);
        tracker.UpdateTask(fix, TaskStatus.Done, "python");

        await drake.ReopenFixedTasksAsync();

        task.Status.Should().Be(TaskStatus.Failed);
        (await OpenCard(task)).Should().BeNull("the person already decided");
    }

    private const string SplitReply = """
        { "action": "split", "reason": "still too big", "remaining": "Wire the parts together",
          "subtasks": [ { "title": "Half one", "description": "a.ts" }, { "title": "Half two", "description": "b.ts" } ] }
        """;

    [Fact]
    public async Task A_split_part_is_not_split_again_without_a_person()
    {
        var (drake, tracker) = NewDrake();
        GiveWyvern(drake, SplitReply);
        var part = tracker.AddTask("[api-1-s1] Login and logout");
        tracker.UpdateTask(part, TaskStatus.Working, "python");

        await drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, part));

        tracker.GetAllTasks().Should().NotContain(t => t.Task.StartsWith("[api-1-s1-s"), "no part of a part is made");
        part.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await OpenCard(part))!.Question.Should().Contain("a part is not split again without a person");
    }

    [Fact]
    public async Task A_task_that_is_no_split_part_still_splits()
    {
        var (drake, tracker) = NewDrake();
        GiveWyvern(drake, SplitReply);
        var task = tracker.AddTask("[api-1] Build the auth API");
        tracker.UpdateTask(task, TaskStatus.Working, "python");

        await drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, task));

        tracker.GetAllTasks().Should().Contain(t => t.Task.StartsWith("[api-1-s1]"));
        task.AutomaticAttempts.Should().Be(1);
    }

    // --- CR-14: the nudge ----------------------------------------------------------------------------

    private sealed class ScriptedProvider(Func<int, LlmResponse> script) : ILlmProvider
    {
        private int _calls;
        public List<List<Message>> Requests { get; } = new();
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            return Task.FromResult(script(++_calls));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Step(int index) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = Guid.NewGuid().ToString("N"), Name = "update_plan_step",
            Input = new Dictionary<string, object> { ["step_index"] = index, ["status"] = "completed" } }]
    };

    private static LlmResponse Talk => new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "I will now do step 2." }] };

    private Kobold PlanKobold(ScriptedProvider provider)
    {
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "build the API");
        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "write the store" },
                new ImplementationStep { Index = 2, Title = "write the routes" },
            ]
        };
        return kobold;
    }

    private static bool IsNudge(List<Message> request) =>
        request[^1].Role == "user" && request[^1].Content is string text && text.Contains("Step 2 (write the routes) is still open");

    [Fact]
    public async Task A_turn_ending_with_steps_open_is_nudged_once_and_the_run_can_finish()
    {
        var provider = new ScriptedProvider(call => call switch { 1 => Step(1), 2 => Talk, 3 => Step(2), _ => Talk });
        var kobold = PlanKobold(provider);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Count(IsNudge).Should().Be(1);
        kobold.Status.Should().Be(KoboldStatus.Done, "the nudged turn did the open step");
    }

    [Fact]
    public async Task A_model_that_only_talks_is_nudged_once_then_the_run_ends_unfinished()
    {
        var provider = new ScriptedProvider(call => call == 1 ? Step(1) : Talk);
        var kobold = PlanKobold(provider);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Should().HaveCount(3, "the run, its ending turn, and one nudge");
        provider.Requests.Count(IsNudge).Should().Be(1);
        kobold.Status.Should().Be(KoboldStatus.Working, "steps are open: the task resumes, counted, on its next run");
    }

    [Fact]
    public async Task The_basic_plan_path_is_nudged_too()
    {
        var provider = new ScriptedProvider(call => call switch { 1 => Step(1), 2 => Talk, 3 => Step(2), _ => Talk });
        var kobold = PlanKobold(provider);

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 10);

        provider.Requests.Count(IsNudge).Should().Be(1);
        kobold.ImplementationPlan!.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
    }
}
