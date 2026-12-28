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
/// A task refinement changes the task it was asked for (TASK-257, FEATURE-032 D3). Wyvern's answer is parsed into a
/// proposal (split, add_dependency, revise, remove, no_change) and Drake applies it: a split narrows the original, which
/// waits on its new parts; a missing dependency is an existing task's tag or a new task; a revision rewrites the task
/// for a fresh plan; a removal cancels it. An applied refinement stops the task's run, and that run's end no longer
/// writes over the new state; the task hears what was done through TASK-026's note. No change, or an answer that does
/// not parse, changes nothing and the run carries on.
/// </summary>
public class TaskRefinementTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private KoboldFactory _kobolds = null!;
    private const string ProjectId = "proj-refine";
    private const string ApiTask = "[api-1] Create the auth API (src/api/auth.ts): login, logout, refresh, password reset (depends on: db-1)";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_refine_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        File.WriteAllText(Path.Combine(_dir, "specification.md"), "# Shop\n\nUsers sign in with email and password.");
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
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

    // --- parsing Wyvern's answer --------------------------------------------------------------------

    [Fact]
    public void A_split_parses_into_its_remaining_part_and_its_sub_tasks()
    {
        var r = WyvernRefinementResult.Parse("""
            Here it is:
            ```json
            { "action": "split", "reason": "four endpoints at once",
              "remaining": "Wire the auth routes together",
              "subtasks": [ { "title": "Login and logout", "description": "src/api/login.ts" },
                            { "title": "Refresh and reset", "description": "src/api/refresh.ts" } ] }
            ```
            """);

        r.Action.Should().Be(RefinementAction.Split);
        r.Problem.Should().BeNull();
        r.Reason.Should().Be("four endpoints at once");
        r.Remaining.Should().Be("Wire the auth routes together");
        r.Subtasks.Select(s => s.Title).Should().Equal("Login and logout", "Refresh and reset");
    }

    [Theory]
    [InlineData("""{ "action": "add_dependency", "reason": "needs the users table", "dependsOn": "db-2" }""", RefinementAction.AddDependency)]
    [InlineData("""{ "action": "add_dependency", "reason": "needs a mailer", "newDependency": { "title": "Mailer", "description": "src/mail.ts" } }""", RefinementAction.AddDependency)]
    [InlineData("""{ "action": "revise", "reason": "no SMS provider", "revised": "Create the auth API with email reset only" }""", RefinementAction.ReviseComplexity)]
    [InlineData("""{ "action": "remove", "reason": "the specification dropped it" }""", RefinementAction.Remove)]
    [InlineData("""{ "action": "no_change", "reason": "the Kobold can finish it" }""", RefinementAction.NoChange)]
    public void Each_action_parses(string reply, RefinementAction action)
    {
        var r = WyvernRefinementResult.Parse(reply);

        r.Action.Should().Be(action);
        r.Problem.Should().BeNull();
    }

    [Theory]
    [InlineData("I think it should be split.")]
    [InlineData("""{ "action": "explode", "reason": "x" }""")]
    [InlineData("""{ "action": "split", "reason": "x", "remaining": "rest", "subtasks": [ { "title": "only one", "description": "d" } ] }""")]
    [InlineData("""{ "action": "split", "reason": "x", "subtasks": [ { "title": "a", "description": "d" }, { "title": "b", "description": "d" } ] }""")]
    [InlineData("""{ "action": "add_dependency", "reason": "x" }""")]
    [InlineData("""{ "action": "add_dependency", "reason": "x", "dependsOn": "db-2", "newDependency": { "title": "t", "description": "d" } }""")]
    [InlineData("""{ "action": "revise", "reason": "x" }""")]
    [InlineData("""{ "action": "remove" }""")]
    public void An_answer_that_cannot_be_applied_is_no_change_with_the_reason(string reply)
    {
        var r = WyvernRefinementResult.Parse(reply);

        r.Action.Should().Be(RefinementAction.NoChange);
        r.Problem.Should().NotBeNullOrWhiteSpace();
    }

    // --- Wyvern asks with the task and its area -----------------------------------------------------

    /// <summary>Answers every call with one reply and records each request's text.</summary>
    private sealed class CannedProvider(string reply) : ILlmProvider
    {
        /// <summary>What happens while Wyvern is thinking.</summary>
        public Func<Task>? Meanwhile { get; set; }
        public List<string> Sent { get; } = new();
        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Sent.Add(System.Text.Json.JsonSerializer.Serialize(messages));
            if (Meanwhile != null)
                await Meanwhile();
            return new LlmResponse
            {
                StopReason = "end_turn",
                Content = new List<ContentBlock> { new() { Type = "text", Text = reply } }
            };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private (Wyvern Wyvern, CannedProvider Provider) WyvernAnswering(string reply)
    {
        var provider = new CannedProvider(reply);
        var options = new AgentOptions { WorkingDirectory = _dir, Verbose = false };
        return (new Wyvern("shop", Path.Combine(_dir, "specification.md"), new WyvernAgent(provider, options), "canned",
            new Dictionary<string, string>(), options, _dir), provider);
    }

    private static EscalationAlert Alert(EscalationType type, string taskId, string? workerId = null) => new()
    {
        Id = "esc-ref-1",
        ProjectId = ProjectId,
        TaskId = taskId,
        WorkerId = workerId,
        Type = type,
        Summary = "Kobold requested escalation: too much for one task",
        ReflectionHistory = [new ReflectionEntry { Blockers = "four endpoints and their tests do not fit" }]
    };

    [Fact]
    public async Task Wyvern_is_asked_with_the_task_text_and_the_areas_other_tasks()
    {
        var (wyvern, provider) = WyvernAnswering("""{ "action": "no_change", "reason": "fine" }""");

        var alert = Alert(EscalationType.NeedsSplit, "t-1");
        var r = await wyvern.RefineTaskAsync("t-1", "backend", alert, alert.ReflectionHistory,
            ApiTask, ["[db-1] Create the users table — done", "[db-2] Create the sessions table — to do"]);

        r.Action.Should().Be(RefinementAction.NoChange);
        var sent = provider.Sent.Should().ContainSingle().Subject;
        sent.Should().Contain("Create the auth API").And.Contain("[db-2] Create the sessions table")
            .And.Contain("four endpoints and their tests do not fit");
    }

    // --- Drake applies it ---------------------------------------------------------------------------

    private sealed record Setup(Drake Drake, TaskTracker Tracker, TaskRecord Task, KoboldPlanService Plans, string TaskFile);

    private Setup NewDrake(string wyvernReply, SqlPendingDecisionRepository? decisions = null)
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var tracker = new TaskTracker();
        var db1 = tracker.AddTask("[db-1] Create the users table");
        tracker.UpdateTask(db1, TaskStatus.Done, "sql");
        tracker.AddTask("[db-2] Create the sessions table (depends on: db-1)");
        var task = tracker.AddTask(ApiTask, featureId: "f-auth");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        var taskFile = Path.Combine(_dir, "tasks", "backend-tasks.md");
        var drake = new Drake(_kobolds, tracker, taskFile, "ollama", projectId: ProjectId, planService: plans,
            pendingDecisions: decisions);
        drake.SetWyvern(WyvernAnswering(wyvernReply).Wyvern);
        return new Setup(drake, tracker, task, plans, taskFile);
    }

    // --- a parked task's answer or timeout (TASK-353) -------------------------------------------------

    private const string ParkedSplitReply = """
        { "action": "split", "reason": "too much at once", "remaining": "Wire the auth routes together",
          "subtasks": [ { "title": "Login and logout", "description": "src/api/login.ts" },
                        { "title": "Refresh and reset", "description": "src/api/refresh.ts" } ] }
        """;
    private const string ReviseReply = """{ "action": "revise", "reason": "no SMS provider", "revised": "Create the auth API with email reset only" }""";
    private const string DependencyReply = """{ "action": "add_dependency", "reason": "needs the sessions table", "dependsOn": "db-2" }""";
    private const string RemoveReply = """{ "action": "remove", "reason": "the specification dropped it" }""";

    private async Task<(Setup S, SqlPendingDecisionRepository Decisions, PendingDecision Card, CannedProvider Wyvern)> Parked(
        EscalationType type, string reply)
    {
        var decisions = new SqlPendingDecisionRepository(Path.Combine(_dir, "koboldlair.db"));
        await decisions.InitializeAsync();
        var s = NewDrake(reply, decisions);
        var (wyvern, provider) = WyvernAnswering(reply);
        s.Drake.SetWyvern(wyvern);
        (await s.Drake.ParkTaskAsync(s.Task, new PendingDecision
        {
            Disposition = EscalationDisposition.HumanDecisionRequired, Source = PendingDecisionSource.Escalation,
            Question = "too much for one task", Escalation = Alert(type, s.Task.Id), Timeout = TimeSpan.FromHours(1)
        })).Should().BeTrue();
        TaskLifecycle.IsParked(s.Task.Status).Should().BeTrue();
        return (s, decisions, (await decisions.GetUnresolvedForProjectAsync(ProjectId)).Single(), provider);
    }

    private static async Task Settle(Setup s, SqlPendingDecisionRepository decisions, PendingDecision card, bool byTimeout)
    {
        if (!byTimeout)
        {
            (await s.Drake.ResolvePendingDecisionAsync(card.Id, PendingDecisionNotification.HandleAutomatically))
                .Should().Be(DecisionAnswerResult.Resolved);
            return;
        }
        (await s.Drake.ExpirePendingDecisionsAsync(DateTime.UtcNow.AddHours(2))).Should().Be(1);
    }

    [Theory]
    [InlineData(EscalationType.NeedsSplit, ParkedSplitReply, false)]
    [InlineData(EscalationType.NeedsSplit, ParkedSplitReply, true)]
    [InlineData(EscalationType.TaskInfeasible, ReviseReply, false)]
    [InlineData(EscalationType.TaskInfeasible, ReviseReply, true)]
    [InlineData(EscalationType.MissingDependency, DependencyReply, false)]
    [InlineData(EscalationType.MissingDependency, DependencyReply, true)]
    [InlineData(EscalationType.TaskInfeasible, RemoveReply, false)]
    [InlineData(EscalationType.TaskInfeasible, RemoveReply, true)]
    public async Task Handled_automatically_or_timed_out_a_parked_task_is_refined(EscalationType type, string reply, bool byTimeout)
    {
        var (s, decisions, card, _) = await Parked(type, reply);

        await Settle(s, decisions, card, byTimeout);

        s.Task.Status.Should().Be(reply == RemoveReply ? TaskStatus.Cancelled : TaskStatus.Unassigned);
        switch (reply)
        {
            case ParkedSplitReply:
                s.Task.Task.Should().Contain("Wire the auth routes together");
                s.Task.Dependencies.Should().Equal("db-1", "api-1-s1", "api-1-s2");
                break;
            case ReviseReply:
                s.Task.Task.Should().Contain("email reset only");
                break;
            case DependencyReply:
                s.Task.Dependencies.Should().Equal("db-1", "db-2");
                break;
        }
        (await decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty("it is not sent back to the person");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reload_while_Wyvern_is_asked_does_not_refine_the_task_a_second_time(bool byTimeout)
    {
        var (s, decisions, card, wyvern) = await Parked(EscalationType.NeedsSplit, ParkedSplitReply);
        TaskStatus? during = null;
        wyvern.Meanwhile = async () =>
        {
            wyvern.Meanwhile = null;
            await s.Drake.ReconcilePendingDecisionsAsync();
            during = s.Task.Status;
        };

        await Settle(s, decisions, card, byTimeout);

        during.Should().Be(TaskStatus.AwaitingHumanDecision, "it waits for its refinement");
        wyvern.Sent.Should().ContainSingle();
        s.Tracker.GetAllTasks().Count(t => t.Task.StartsWith("[api-1-s")).Should().Be(2);
    }

    [Fact]
    public async Task A_task_waiting_on_another_decision_by_then_is_left_alone()
    {
        var (s, decisions, card, wyvern) = await Parked(EscalationType.NeedsSplit, ParkedSplitReply);
        wyvern.Meanwhile = () => decisions.CreateAsync(new PendingDecision
        {
            ProjectId = ProjectId, TaskId = s.Task.Id, Disposition = EscalationDisposition.HumanDecisionRequired,
            Source = PendingDecisionSource.Escalation, Question = "another question"
        });

        await Settle(s, decisions, card, byTimeout: false);

        s.Task.Task.Should().Be(ApiTask);
        s.Task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "its other decision is still open");
    }

    /// <summary>A Kobold running the task, with its run registered as Drake's executor registers it.</summary>
    private async Task<(Kobold Kobold, CancellationTokenSource Run)> Running(Setup s)
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = s.Task.Id, TaskDescription = ApiTask, Status = PlanStatus.InProgress, CurrentStepIndex = 1,
            Steps =
            [
                new ImplementationStep { Index = 1, Title = "Login endpoint", Status = StepStatus.Completed },
                new ImplementationStep { Index = 2, Title = "Refresh endpoint", Status = StepStatus.InProgress },
            ]
        };
        await s.Plans.SavePlanAsync(plan);
        await s.Plans.SaveConversationCheckpointAsync(plan, [new Message { Role = "user", Content = "work" }]);
        var kobold = _kobolds.CreateKobold("ollama", "typescript", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(s.Task.Id), s.Task.Task, ProjectId);
        kobold.ImplementationPlan = plan;
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Working);
        var run = new CancellationTokenSource();
        s.Drake.BeginRun(s.Task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        s.Drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => s.Drake.EndRun(s.Task.Id, run));
        return (kobold, run);
    }

    private static async Task<KoboldImplementationPlan?> Saved(Setup s)
    {
        await s.Plans.FlushPlanAsync(ProjectId, s.Task.Id);
        return await s.Plans.LoadPlanAsync(ProjectId, s.Task.Id);
    }

    private const string SplitReply = """
        { "action": "split", "reason": "four endpoints at once",
          "remaining": "Wire the auth routes into src/api/auth.ts",
          "subtasks": [ { "title": "Login and logout", "description": "src/api/login.ts. Exports: login, logout" },
                        { "title": "Refresh and reset", "description": "src/api/refresh.ts. Exports: refresh, reset" } ] }
        """;

    [Fact]
    public async Task A_split_narrows_the_task_to_wait_on_its_new_parts_and_stops_its_run()
    {
        var s = NewDrake(SplitReply);
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString()));

        var parts = s.Tracker.GetAllTasks().Where(t => TaskTags.Of(t.Task) is "api-1-s1" or "api-1-s2").OrderBy(t => t.Task).ToList();
        parts.Should().HaveCount(2);
        parts[0].Task.Should().StartWith("[api-1-s1] Login and logout").And.Contain("src/api/login.ts");
        parts[0].Dependencies.Should().Equal("db-1");
        parts[1].Dependencies.Should().Equal("db-1", "api-1-s1");
        parts.Should().OnlyContain(p => p.Status == TaskStatus.Unassigned && p.Priority == s.Task.Priority);
        parts.Should().OnlyContain(p => p.FeatureId == "f-auth", "its parts are the same feature's work (TASK-371)");

        s.Task.Task.Should().StartWith("[api-1] Wire the auth routes into src/api/auth.ts");
        s.Task.Dependencies.Should().Equal("db-1", "api-1-s1", "api-1-s2");
        s.Task.Task.Should().Contain("(depends on: db-1, api-1-s1, api-1-s2)", "the clause is what a reload reads");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        run.IsCancellationRequested.Should().BeTrue("the run is stopped at once");
        File.ReadAllText(s.TaskFile).Should().Contain("api-1-s2");

        var plan = (await Saved(s))!;
        plan.Status.Should().Be(PlanStatus.Failed, "the narrowed task starts on a fresh plan");
        plan.ResolutionNotes.Should().ContainSingle().Which.Text
            .Should().StartWith(EscalationResolutionNote.TagFor("esc-ref-1")).And.Contain("api-1-s1").And.Contain("four endpoints at once");
        (await s.Plans.LoadConversationCheckpointAsync(ProjectId, s.Task.Id)).Should().BeNull("the old conversation is not resumed");
    }

    [Fact]
    public async Task The_stopped_runs_end_does_not_write_over_the_refined_state()
    {
        var s = NewDrake(SplitReply);
        var (kobold, _) = await Running(s);
        await s.Drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString()));

        await s.Drake.SyncTaskFromKoboldAsync(kobold);

        s.Task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_cancelled_tasks_run_ending_does_not_write_over_the_cancel()
    {
        // The same guard covers TASK-210's cancel of a running task
        var s = NewDrake(SplitReply);
        var (kobold, _) = await Running(s);
        await s.Drake.CancelTaskAsync(s.Task.Id, "not needed");

        await s.Drake.SyncTaskFromKoboldAsync(kobold);

        s.Task.Status.Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task A_missing_dependency_on_an_existing_task_makes_the_task_wait_on_it_and_keeps_its_plan()
    {
        var s = NewDrake("""{ "action": "add_dependency", "reason": "sessions are needed for refresh", "dependsOn": "db-2" }""");
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.MissingDependency, s.Task.Id, kobold.Id.ToString()));

        s.Task.Dependencies.Should().Equal("db-1", "db-2");
        s.Task.Task.Should().Contain("(depends on: db-1, db-2)").And.Contain("password reset");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        run.IsCancellationRequested.Should().BeTrue();
        var plan = (await Saved(s))!;
        plan.Status.Should().Be(PlanStatus.InProgress, "the finished steps stay done");
        plan.Steps[0].Status.Should().Be(StepStatus.Completed);
        plan.ResolutionNotes.Should().ContainSingle().Which.Text.Should().Contain("db-2");
    }

    [Fact]
    public async Task A_missing_dependency_nobody_covers_is_created_as_a_new_task()
    {
        var s = NewDrake("""{ "action": "add_dependency", "reason": "password reset needs a mailer", "newDependency": { "title": "Mailer", "description": "src/mail.ts. Exports: sendMail" } }""");
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.MissingDependency, s.Task.Id, kobold.Id.ToString()));

        var mailer = s.Tracker.GetAllTasks().Should().ContainSingle(t => TaskTags.Of(t.Task) == "api-1-d1").Subject;
        mailer.Task.Should().StartWith("[api-1-d1] Mailer").And.Contain("sendMail");
        mailer.Dependencies.Should().Equal("db-1");
        mailer.FeatureId.Should().Be("f-auth", "the task waiting on it works in that feature's branch (TASK-371)");
        s.Task.Dependencies.Should().Equal("db-1", "api-1-d1");
    }

    [Theory]
    [InlineData("api-1", "the task itself")]
    [InlineData("web-9", "no such task in this area")]
    public async Task A_dependency_that_cannot_be_added_changes_nothing_and_the_task_runs_on(string tag, string why)
    {
        var s = NewDrake($$"""{ "action": "add_dependency", "reason": "x", "dependsOn": "{{tag}}" }""");
        var (kobold, run) = await Running(s);
        var alert = Alert(EscalationType.MissingDependency, s.Task.Id, kobold.Id.ToString());

        await s.Drake.HandleEscalationAsync(alert);

        s.Task.Task.Should().Be(ApiTask, why);
        // Its run stopped for the escalation (TASK-269); the task runs on, as it was
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        run.IsCancellationRequested.Should().BeTrue();
        alert.Resolution.Should().Contain(tag);
    }

    [Fact]
    public async Task A_dependency_on_a_task_that_waits_on_this_one_is_refused_as_a_cycle()
    {
        var s = NewDrake("""{ "action": "add_dependency", "reason": "x", "dependsOn": "web-1" }""");
        s.Tracker.AddTask("[web-1] Login page (depends on: api-1)");
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.MissingDependency, s.Task.Id, kobold.Id.ToString()));

        s.Task.Dependencies.Should().Equal("db-1");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_revision_rewrites_the_task_keeping_its_tag_and_dependencies_for_a_fresh_plan()
    {
        var s = NewDrake("""{ "action": "revise", "reason": "no SMS provider is available", "revised": "Create the auth API (src/api/auth.ts): login, logout, refresh, email-only password reset" }""");
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, s.Task.Id, kobold.Id.ToString()));

        s.Task.Task.Should().Be("[api-1] Create the auth API (src/api/auth.ts): login, logout, refresh, email-only password reset (depends on: db-1)");
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        run.IsCancellationRequested.Should().BeTrue();
        var plan = (await Saved(s))!;
        plan.Status.Should().Be(PlanStatus.Failed);
        plan.ResolutionNotes.Should().ContainSingle().Which.Text.Should().Contain("no SMS provider is available");
    }

    [Fact]
    public async Task A_removal_cancels_the_task_with_Wyverns_reason()
    {
        var s = NewDrake("""{ "action": "remove", "reason": "the specification no longer asks for it" }""");
        var (kobold, run) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.TaskInfeasible, s.Task.Id, kobold.Id.ToString()));

        s.Task.Status.Should().Be(TaskStatus.Cancelled);
        s.Task.ErrorMessage.Should().Contain("the specification no longer asks for it");
        run.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{ "action": "no_change", "reason": "it can be finished as it is" }""", "it can be finished as it is")]
    [InlineData("I would split it.", "JSON")]
    public async Task No_change_or_an_answer_that_does_not_parse_with_no_one_to_ask_leaves_the_task_to_run_on(string reply, string why)
    {
        var s = NewDrake(reply);
        var (kobold, run) = await Running(s);
        var alert = Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString());

        await s.Drake.HandleEscalationAsync(alert);

        s.Task.Task.Should().Be(ApiTask);
        s.Task.Status.Should().Be(TaskStatus.Unassigned);
        s.Tracker.GetAllTasks().Should().HaveCount(3);
        alert.Status.Should().Be(EscalationStatus.Resolved);
        alert.Resolution.Should().StartWith("Wyvern refinement: no change").And.Contain(why);
    }

    // --- the fresh plan keeps the notes ---------------------------------------------------------------

    [Fact]
    public async Task A_plan_replaced_by_a_refinement_passes_its_notes_to_the_new_plan()
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "shop", OwnerId = "o", Paths = { Output = _dir } });
        var plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
        var taskId = Guid.NewGuid();
        var note = new ResolutionNote { EscalationId = "esc-old", Text = $"{EscalationResolutionNote.TagFor("esc-old")} split" };
        await plans.SavePlanAsync(new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = taskId.ToString(), TaskDescription = ApiTask, Status = PlanStatus.Failed,
            Steps = [new ImplementationStep { Index = 1, Title = "old" }], ResolutionNotes = [note]
        });
        var planner = new KoboldPlannerAgent(new CannedPlanner(), new AgentOptions { WorkingDirectory = _workspace, MaxIterations = 3 });
        var kobold = _kobolds.CreateKobold("ollama", "typescript", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(taskId, "[api-1] Wire the auth routes", ProjectId);

        var plan = await kobold.EnsurePlanAsync(plans, planner);

        plan.Steps.Select(st => st.Title).Should().Equal("Wire the routes");
        plan.ResolutionNotes.Should().ContainSingle().Which.EscalationId.Should().Be("esc-old");
    }

    /// <summary>A planner that answers with a one-step plan.</summary>
    private sealed class CannedPlanner : ILlmProvider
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
                    Content = new List<ContentBlock>
                    {
                        new()
                        {
                            Type = "tool_use", Id = "p1", Name = "create_implementation_plan",
                            Input = new Dictionary<string, object>
                            {
                                ["steps"] = System.Text.Json.JsonDocument.Parse(
                                    """[{"title":"Wire the routes","description":"d","files_to_modify":["src/api/auth.ts"]}]""").RootElement.Clone()
                            }
                        }
                    }
                }
                : new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = "planned" } } });

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // --- TASK-027: a reshaped task's spend is counted again from the reshape ------------------------

    /// <summary>A reader whose task has spent $7.50 in all, measured from the baseline it is given.</summary>
    private static Func<string, string, double, CancellationToken, Task<SpendSnapshot?>> SpentSoFar(List<double> baselines) =>
        (_, _, baseline, _) => { baselines.Add(baseline); return Task.FromResult<SpendSnapshot?>(new SpendSnapshot(7.5 - baseline, 10, "task")); };

    [Theory]
    [InlineData(SplitReply, EscalationType.NeedsSplit, 7.5)]
    [InlineData("""{ "action": "revise", "reason": "no SMS", "revised": "Create the auth API with email reset only" }""", EscalationType.TaskInfeasible, 7.5)]
    [InlineData("""{ "action": "add_dependency", "reason": "sessions first", "dependsOn": "db-2" }""", EscalationType.MissingDependency, 0)]
    public async Task A_split_or_rewrite_counts_the_tasks_spend_again_from_here_and_a_dependency_does_not(
        string reply, EscalationType type, double baseline)
    {
        var s = NewDrake(reply);
        s.Drake.SpendReader = SpentSoFar(new List<double>());
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(type, s.Task.Id, kobold.Id.ToString()));

        s.Task.SpendBaselineUsd.Should().Be(baseline, "a dependency keeps the task's plan, so its work goes on");
    }

    [Fact]
    public async Task A_Kobold_reads_its_tasks_spend_from_the_baseline()
    {
        var s = NewDrake(SplitReply);
        var baselines = new List<double>();
        s.Drake.SpendReader = SpentSoFar(baselines);
        s.Task.SpendBaselineUsd = 6;

        var kobold = await s.Drake.SummonKoboldAsync(s.Task, "typescript");
        var spend = await kobold!.SpendLookup()!(default);

        baselines.Should().Equal(6);
        spend!.SpentUsd.Should().Be(1.5);
    }

    [Fact]
    public async Task Without_spend_awareness_a_reshape_leaves_the_baseline_alone()
    {
        var s = NewDrake(SplitReply);
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString()));

        s.Task.SpendBaselineUsd.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_spend_read_leaves_the_baseline_and_the_split_still_applies()
    {
        var s = NewDrake(SplitReply);
        s.Task.SpendBaselineUsd = 2;
        s.Drake.SpendReader = (_, _, _, _) => throw new InvalidOperationException("database down");
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString()));

        s.Task.SpendBaselineUsd.Should().Be(2);
        s.Task.Task.Should().StartWith("[api-1] Wire the auth routes");
        s.Task.Status.Should().Be(TaskStatus.Unassigned, "the reshape finishes without the read");
    }

    [Fact]
    public async Task A_task_reshaped_again_counts_from_its_whole_spend_so_far()
    {
        var s = NewDrake(SplitReply);
        s.Task.SpendBaselineUsd = 2; // reshaped before, at $2
        s.Drake.SpendReader = SpentSoFar(new List<double>());
        var (kobold, _) = await Running(s);

        await s.Drake.HandleEscalationAsync(Alert(EscalationType.NeedsSplit, s.Task.Id, kobold.Id.ToString()));

        s.Task.SpendBaselineUsd.Should().Be(7.5, "the new count starts at everything spent, not at what was spent since $2");
    }
}
