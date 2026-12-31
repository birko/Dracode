using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A person approves a plan revision or a task refinement before it is applied (TASK-255, FEATURE-029): with the
/// gate's knob on, the change answering an escalation waits on a card showing it, and the old plan or task stays in
/// force. Apply applies it; Reject keeps everything and the task resumes hearing the person's words; Ask for another
/// proposal (or free text) asks again with those words on a new card; a timeout applies it. Changes made for an explicit
/// disposition (the acceptance check's reopen, a person's "Handle it automatically") never wait.
/// </summary>
public class ProposalApprovalTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private const string ProjectId = "proj-approve";
    private const string ApiTask = "[api-1] Create the auth API (src/api/auth.ts): login, refresh (depends on: db-1)";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_approve_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in.");
        var db = Path.Combine(_dir, "koboldlair.db");
        var projects = new SqlProjectRepository(db);
        await projects.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private sealed class FixedApproval(ProposalApproval approval) : IProposalApprovalPolicy
    {
        public ProposalApproval ApprovalFor(string projectId) => approval;
    }

    /// <summary>A planner whose every revision adds one step named after the revision's number; records what it was sent.</summary>
    private sealed class PlannerProvider : ILlmProvider
    {
        private int _calls;
        public int Revisions => (_calls + 1) / 2;
        public List<string> Sent { get; } = new();
        /// <summary>Runs as each call starts, after the count: what happens while a revision is being written.</summary>
        public Action? DuringCall { get; set; }
        /// <summary>The next revision answers with no plan (the planner gives up).</summary>
        public bool FailNext { get; set; }
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Sent.Add(System.Text.Json.JsonSerializer.Serialize(messages));
            var call = Interlocked.Increment(ref _calls);
            DuringCall?.Invoke();
            if (FailNext && call % 2 == 1)
                return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = "no plan" } } });
            return Task.FromResult(call % 2 == 1
                ? new LlmResponse
                {
                    StopReason = "tool_use",
                    Content = new List<ContentBlock>
                    {
                        new()
                        {
                            Type = "tool_use", Id = $"p{call}", Name = "create_implementation_plan",
                            Input = new Dictionary<string, object>
                            {
                                ["steps"] = System.Text.Json.JsonDocument.Parse(
                                    $$"""[{"title":"Revision {{(call + 1) / 2}}: refresh through the proxy","description":"d","files_to_modify":["src/api/auth.ts"]}]""").RootElement.Clone()
                            }
                        }
                    }
                }
                : new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = "revised" } } });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CannedProvider(string reply) : ILlmProvider
    {
        public int Calls;
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn",
                Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private const string SplitReply = """
        { "action": "split", "reason": "two endpoints at once",
          "remaining": "Wire the routes", "subtasks": [ { "title": "Login", "description": "src/login.ts" },
                                                       { "title": "Refresh", "description": "src/refresh.ts" } ] }
        """;

    private sealed record Setup(Drake Drake, TaskTracker Tracker, TaskRecord Task, KoboldPlanService Plans,
        PlannerProvider Planner, CannedProvider Wyvern, CancellationTokenSource Run);

    private async Task<Setup> NewDrake(ProposalApproval approval, string wyvernReply = SplitReply)
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var planner = new PlannerProvider();
        var tracker = new TaskTracker();
        var db1 = tracker.AddTask("[db-1] Create the users table");
        tracker.UpdateTask(db1, TaskStatus.Done, "sql");
        var task = tracker.AddTask(ApiTask);
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama", projectId: ProjectId,
            planService: plans, pendingDecisions: _decisions,
            plannerAgent: new KoboldPlannerAgent(planner, new AgentOptions { WorkingDirectory = _workspace, MaxIterations = 3 }))
        {
            ProposalPolicy = new FixedApproval(approval)
        };
        var wyvern = new CannedProvider(wyvernReply);
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        drake.SetWyvern(new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(wyvern, options), "canned",
            new Dictionary<string, string>(), options, _dir));

        await plans.SavePlanAsync(new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = task.Id, TaskDescription = ApiTask, Status = PlanStatus.InProgress, CurrentStepIndex = 1,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Login endpoint", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "Refresh with fetch()", Status = StepStatus.InProgress },
            ]
        });
        var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => drake.EndRun(task.Id, run));
        return new Setup(drake, tracker, task, plans, planner, wyvern, run);
    }

    private static EscalationAlert Alert(Setup s, EscalationType type) => new()
    {
        Id = $"esc-{Guid.NewGuid():N}"[..12],
        ProjectId = ProjectId,
        TaskId = s.Task.Id,
        WorkerId = Guid.NewGuid().ToString(),
        AgentType = "typescript",
        Type = type,
        Summary = "Kobold requested escalation: fetch() is blocked by CORS",
        ReflectionHistory = [new ReflectionEntry { Blockers = "the browser cannot reach the auth API" }]
    };

    private async Task<KoboldImplementationPlan> Saved(Setup s)
    {
        await s.Plans.FlushPlanAsync(ProjectId, s.Task.Id);
        return (await s.Plans.LoadPlanAsync(ProjectId, s.Task.Id))!;
    }

    private async Task<PendingDecision> OpenCard() => (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle().Subject;

    // --- plan revisions -----------------------------------------------------------------------------

    [Fact]
    public async Task With_plan_revision_approval_on_the_revision_waits_on_a_card_and_the_old_plan_stays()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));

        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        s.Run.IsCancellationRequested.Should().BeTrue("the task is parked");
        var card = await OpenCard();
        card.Source.Should().Be(PendingDecisionSource.Proposal);
        card.Question.Should().Contain("Apply this plan revision?").And.Contain("Kept as done: step 1 (Login endpoint)")
            .And.Contain("Revision 1: refresh through the proxy").And.Contain("the browser cannot reach the auth API");
        (await Saved(s)).Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Refresh with fetch()");
    }

    [Fact]
    public async Task With_the_knob_off_the_revision_is_applied_at_once_as_before()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true));

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));

        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        (await Saved(s)).Steps.Select(st => st.Title).Should().Contain("Revision 1: refresh through the proxy");
    }

    [Fact]
    public async Task Apply_revises_the_plan_and_the_task_runs_again_hearing_the_revision()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var card = await OpenCard();

        (await s.Drake.ResolvePendingDecisionAsync(card.Id, ChangeProposal.Apply)).Should().Be(DecisionAnswerResult.Resolved);

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        var plan = await Saved(s);
        plan.Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Revision 1: refresh through the proxy");
        plan.ResolutionNotes.Should().ContainSingle().Which.Text.Should().Contain("Revision 1");
        s.Task.AutomaticAttempts.Should().Be(0, "a person approved it");
        var heard = (await s.Drake.LoadHumanAnswersAsync(s.Task.Id))!.Should().ContainSingle().Subject;
        heard.ToMessage().Should().Contain("A person approved the change proposed for your escalation");
    }

    [Fact]
    public async Task Reject_keeps_the_old_plan_and_the_task_resumes_hearing_the_persons_words()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var card = await OpenCard();

        await s.Drake.ResolvePendingDecisionAsync(card.Id, "Reject: configure CORS on the API instead");

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        (await Saved(s)).Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Refresh with fetch()");
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        var heard = (await s.Drake.LoadHumanAnswersAsync(s.Task.Id))!.Should().ContainSingle().Subject;
        heard.ToMessage().Should().Contain("rejected the change").And.Contain("carry on with your plan")
            .And.Contain("configure CORS on the API instead");
    }

    [Theory]
    [InlineData("Ask for another proposal: keep fetch() and add a CORS header", "keep fetch() and add a CORS header")]
    [InlineData("keep fetch() and add a CORS header", "keep fetch() and add a CORS header")]
    public async Task Asking_for_another_proposal_asks_the_planner_again_with_the_words_on_a_new_card(string answer, string words)
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var first = await OpenCard();

        await s.Drake.ResolvePendingDecisionAsync(first.Id, answer);

        s.Planner.Revisions.Should().Be(2);
        s.Planner.Sent[^2].Should().Contain(words, "the planner hears what the person asked for");
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "the task waits on the new card");
        var second = await OpenCard();
        second.Id.Should().NotBe(first.Id);
        second.Question.Should().Contain("Revision 2");
        (await Saved(s)).Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Refresh with fetch()");
    }

    [Fact]
    public async Task While_another_proposal_is_written_a_reload_keeps_the_task_parked()
    {
        // TASK-260, found live: the answered card is resolved before the planner runs; a reload meanwhile found no open
        // decision, unparked the task, and it ran and finished before the new card arrived
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var first = await OpenCard();
        TaskStatus? duringRevision = null;
        s.Planner.DuringCall = () =>
        {
            if (s.Planner.Revisions < 2) return;
            s.Drake.ReconcilePendingDecisionsAsync().GetAwaiter().GetResult();
            duringRevision = s.Task.Status;
        };

        await s.Drake.ResolvePendingDecisionAsync(first.Id, "Ask for another proposal: use the proxy");

        duringRevision.Should().Be(TaskStatus.AwaitingHumanDecision, "the task waits for the new proposal, not for a Kobold");
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await OpenCard()).Id.Should().NotBe(first.Id);
    }

    [Fact]
    public async Task When_no_new_proposal_comes_the_next_reload_unparks_the_task_as_before()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var first = await OpenCard();
        s.Planner.FailNext = true;

        await s.Drake.ResolvePendingDecisionAsync(first.Id, "Ask for another proposal");
        await s.Drake.ReconcilePendingDecisionsAsync();

        s.Task.Status.Should().Be(TaskStatus.Unassigned, "the task resumes as it was");
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_timed_out_card_applies_the_revision()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true, Timeout: TimeSpan.FromMinutes(5)));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var card = await OpenCard();

        (await s.Drake.ExpirePendingDecisionsAsync(card.CreatedAt.AddHours(1))).Should().Be(1);

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        (await Saved(s)).Steps.Select(st => st.Title).Should().Contain("Revision 1: refresh through the proxy");
        s.Planner.Revisions.Should().Be(1, "the timeout applies the proposal, it does not ask again");
        s.Task.AutomaticAttempts.Should().Be(1, "nobody approved it, so it counts as an automatic attempt (TASK-393)");
        (await s.Drake.LoadHumanAnswersAsync(s.Task.Id))!.Single().ToMessage().Should().Contain("timed out, so it was applied");
    }

    [Fact]
    public async Task A_revision_for_an_explicit_disposition_such_as_the_acceptance_reopen_never_waits()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach), EscalationDisposition.AutoResolve);

        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        (await Saved(s)).Steps.Select(st => st.Title).Should().Contain("Revision 1: refresh through the proxy");
    }

    // --- task refinements ---------------------------------------------------------------------------

    [Fact]
    public async Task With_refinement_approval_on_a_split_waits_on_a_card_and_the_tasks_stay_as_they_are()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true));

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.NeedsSplit));

        var card = await OpenCard();
        card.Question.Should().Contain("Apply this task refinement?").And.Contain("part 1: Login").And.Contain("part 2: Refresh")
            .And.Contain("api-1 only does: Wire the routes").And.Contain("two endpoints at once");
        s.Tracker.GetAllTasks().Should().HaveCount(2, "nothing is split yet");
        s.Task.Task.Should().Be(ApiTask);
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
    }

    [Fact]
    public async Task Apply_on_a_refinement_card_splits_the_task()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.NeedsSplit));
        var card = await OpenCard();

        await s.Drake.ResolvePendingDecisionAsync(card.Id, "Apply");

        s.Tracker.GetAllTasks().Select(t => TaskTags.Of(t.Task)).Should().Contain(["api-1-s1", "api-1-s2"]);
        s.Task.Dependencies.Should().Equal("db-1", "api-1-s1", "api-1-s2");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task An_approved_removal_cancels_the_task()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true), """{ "action": "remove", "reason": "out of scope" }""");
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.TaskInfeasible));
        var card = await OpenCard();
        card.Question.Should().Contain("api-1 would be cancelled");

        await s.Drake.ResolvePendingDecisionAsync(card.Id, "Apply");

        s.Task.Status.Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task Reject_on_a_refinement_card_leaves_the_tasks_alone()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.NeedsSplit));
        var card = await OpenCard();

        await s.Drake.ResolvePendingDecisionAsync(card.Id, "Reject");

        s.Tracker.GetAllTasks().Should().HaveCount(2);
        s.Task.Task.Should().Be(ApiTask);
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task Asking_for_another_refinement_asks_Wyvern_again()
    {
        var s = await NewDrake(new ProposalApproval(TaskRefinements: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.NeedsSplit));
        var first = await OpenCard();

        await s.Drake.ResolvePendingDecisionAsync(first.Id, "Ask for another proposal: three parts");

        s.Wyvern.Calls.Should().Be(2);
        (await OpenCard()).Id.Should().NotBe(first.Id);
    }

    // --- the card and its storage -------------------------------------------------------------------

    [Fact]
    public async Task The_card_offers_Apply_Reject_and_another_proposal_recommending_Apply_and_survives_the_store()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));
        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        var card = await OpenCard();

        var metadata = PendingDecisionNotification.ToMetadata(card);
        metadata[PendingDecisionNotification.ResponseSchema].Should().Contain("Apply").And.Contain("Reject").And.Contain("Ask for another proposal");
        metadata[PendingDecisionNotification.Recommended].Should().Be("Apply");
        ChangeProposal.Of(card)!.RevisedPlan!.Steps.Select(st => st.Title).Should().Contain("Revision 1: refresh through the proxy");
    }

    [Theory]
    [InlineData("Apply", "Apply", "")]
    [InlineData("apply — looks right", "Apply", "looks right")]
    [InlineData("Reject: keep fetch()", "Reject", "keep fetch()")]
    [InlineData("Ask for another proposal", "Ask for another proposal", "")]
    [InlineData("use the proxy", "Ask for another proposal", "use the proxy")]
    [InlineData("Applying a proxy is wrong", "Ask for another proposal", "Applying a proxy is wrong")]
    public void An_answer_reads_as_its_option_and_the_words_after_it(string answer, string verb, string words) =>
        ChangeProposal.Read(answer).Should().Be((verb, words));

    [Fact]
    public void The_gate_reads_both_knobs_over_the_server_default()
    {
        var gate = new DecisionGate(_ => DecisionGatePolicy.Effective(
            new DecisionGatePolicy { TaskRefinementApproval = true },
            new DecisionGatePolicy { PlanRevisionApproval = true, DecisionTimeoutMinutes = 30 }));

        gate.ApprovalFor("p").Should().Be(new ProposalApproval(true, true, TimeSpan.FromMinutes(30)));
        new DecisionGate(_ => throw new InvalidOperationException()).ApprovalFor("p").Should().Be(new ProposalApproval());
    }

    // --- an escalating run waits for its answer (TASK-269) -------------------------------------------

    [Fact]
    public async Task A_running_tasks_escalation_holds_it_and_is_settled_once_its_run_stopped()
    {
        // Found live (proposal-260): the run went on, a step finished meanwhile, and the revision was dropped
        var s = await NewDrake(new ProposalApproval());
        s.Drake.RunStopWait = TimeSpan.FromSeconds(10);

        var handling = s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));
        await Task.Delay(400);

        s.Drake.IsTaskParked(s.Task.Id).Should().BeTrue("the Kobold stops at its next turn boundary");
        s.Planner.Revisions.Should().Be(0, "nothing is revised while the run goes on");
        handling.IsCompleted.Should().BeFalse();

        s.Drake.EndRun(s.Task.Id, s.Run);
        await handling;

        s.Run.IsCancellationRequested.Should().BeFalse("the run stopped by itself");
        s.Drake.IsHeld(s.Task.Id).Should().BeFalse();
        s.Task.Status.Should().Be(TaskStatus.Unassigned, "it runs again on the revised plan");
        var plan = await Saved(s);
        plan.Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Revision 1: refresh through the proxy");
        plan.ResolutionNotes.Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_that_does_not_stop_in_time_is_cancelled_and_the_escalation_settled()
    {
        var s = await NewDrake(new ProposalApproval());
        s.Drake.RunStopWait = TimeSpan.FromMilliseconds(300);

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));

        s.Run.IsCancellationRequested.Should().BeTrue();
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        (await Saved(s)).Steps.Select(st => st.Title).Should().Contain("Revision 1: refresh through the proxy");
    }

    [Fact]
    public async Task With_approval_on_a_held_tasks_revision_waits_on_the_proposal_card()
    {
        var s = await NewDrake(new ProposalApproval(PlanRevisions: true));

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));

        (await OpenCard()).Source.Should().Be(PendingDecisionSource.Proposal);
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        s.Drake.IsHeld(s.Task.Id).Should().BeFalse("the card holds it now");
    }

    [Fact]
    public async Task A_revision_the_planner_could_not_make_goes_to_a_person_saying_why()
    {
        var s = await NewDrake(new ProposalApproval());
        s.Planner.FailNext = true;
        var alert = Alert(s, EscalationType.WrongApproach);

        await s.Drake.HandleEscalationAsync(alert);

        var card = await OpenCard();
        card.Source.Should().Be(PendingDecisionSource.Escalation);
        card.Question.Should().Contain("The automatic answer failed: the planner returned no revised plan");
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await Saved(s)).Steps.Select(st => st.Title).Should().Equal("Login endpoint", "Refresh with fetch()");
    }

    [Fact]
    public async Task An_error_while_settling_goes_to_a_person_saying_what_it_was()
    {
        var s = await NewDrake(new ProposalApproval());
        s.Planner.DuringCall = () => throw new InvalidOperationException("the planner's provider is down");

        await s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach));

        (await OpenCard()).Question.Should().Contain("The automatic answer failed").And.Contain("the planner's provider is down");
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
    }

    [Fact]
    public async Task An_unusable_refinement_goes_to_a_person()
    {
        var unusable = await NewDrake(new ProposalApproval(), wyvernReply: "I would split it.");
        await unusable.Drake.HandleEscalationAsync(Alert(unusable, EscalationType.NeedsSplit));
        (await OpenCard()).Question.Should().Contain("Wyvern's refinement was unusable");
        unusable.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
    }

    [Fact]
    public async Task A_reasoned_no_change_lets_the_task_run_on_with_no_card()
    {
        var s = await NewDrake(new ProposalApproval(), wyvernReply: """{ "action": "no_change", "reason": "it can be finished as it is" }""");
        var alert = Alert(s, EscalationType.NeedsSplit);

        await s.Drake.HandleEscalationAsync(alert);

        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        alert.Resolution.Should().Contain("it can be finished as it is");
    }

    [Fact]
    public async Task An_escalation_while_another_holds_the_task_is_dropped()
    {
        var s = await NewDrake(new ProposalApproval());
        var first = Alert(s, EscalationType.WrongApproach);
        s.Drake.HoldForEscalation(first).Should().BeTrue();
        var second = Alert(s, EscalationType.NeedsSplit);

        await s.Drake.HandleEscalationAsync(second);

        second.Resolution.Should().StartWith("Dropped: another escalation on the task is being settled");
        s.Wyvern.Calls.Should().Be(0);
        s.Drake.IsHeld(s.Task.Id).Should().BeTrue("the first still holds it");
    }

    [Fact]
    public async Task An_escalation_with_a_disposition_neither_holds_nor_waits()
    {
        var s = await NewDrake(new ProposalApproval());
        s.Drake.RunStopWait = TimeSpan.FromSeconds(30);

        var handling = s.Drake.HandleEscalationAsync(Alert(s, EscalationType.WrongApproach), EscalationDisposition.AutoResolve);
        (await Task.WhenAny(handling, Task.Delay(5000))).Should().BeSameAs(handling);

        s.Run.IsCancellationRequested.Should().BeFalse();
        s.Drake.IsHeld(s.Task.Id).Should().BeFalse();
    }

    [Fact]
    public async Task A_task_that_finished_before_its_run_stopped_drops_the_escalation()
    {
        var s = await NewDrake(new ProposalApproval());
        s.Drake.RunStopWait = TimeSpan.FromSeconds(10);
        var alert = Alert(s, EscalationType.WrongApproach);

        var handling = s.Drake.HandleEscalationAsync(alert);
        await Task.Delay(300);
        s.Tracker.UpdateTask(s.Task, TaskStatus.Done, "typescript");
        s.Drake.EndRun(s.Task.Id, s.Run);
        await handling;

        alert.Resolution.Should().StartWith("Dropped: the task finished before its run stopped");
        s.Planner.Revisions.Should().Be(0);
        s.Task.Status.Should().Be(TaskStatus.Done);
    }

    [Fact]
    public async Task A_held_task_whose_run_stopped_is_no_orphan()
    {
        // Found live (proposal-260c): orphan recovery reran the held task 30 s into its revision
        var s = await NewDrake(new ProposalApproval());
        s.Drake.HoldForEscalation(Alert(s, EscalationType.WrongApproach)).Should().BeTrue();
        s.Drake.EndRun(s.Task.Id, s.Run);

        (await s.Drake.RecoverOrphanedTasksAsync()).Should().Be(0);
        s.Task.Status.Should().Be(TaskStatus.Working);
    }
}
