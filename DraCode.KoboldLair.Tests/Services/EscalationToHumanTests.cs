using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Options;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Drake routes an escalation to a person when its disposition is HumanDecisionRequired (TASK-020, FEATURE-027 D5):
/// the task parks, a decision card is raised, its run is stopped, and an answer resumes it. Every other disposition
/// keeps today's automatic routes.
/// </summary>
public class EscalationToHumanTests : IAsyncLifetime
{
    private string _dir = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;
    private KoboldLairConfiguration _config = null!;
    private const string ProjectId = "proj-route";

    private readonly List<PendingDecision> _raised = new();
    private readonly List<PendingDecision> _resolved = new();

    private sealed class FixedPolicy(EscalationDisposition disposition, TimeSpan? timeout = null) : IEscalationDispositionPolicy
    {
        public EscalationRoute Choose(EscalationAlert alert, TaskRecord? task) => new(disposition, timeout);
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_route_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        var db = Path.Combine(_dir, "koboldlair.db");
        var projects = new SqlProjectRepository(db);
        await projects.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();

        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" },
                    Configuration = new()
                }
            }
        };
        _kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, config);
        _config = config;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private sealed class FixedAskPolicy(AskHumanLimits limits) : IAskHumanPolicy
    {
        public AskHumanLimits For(string projectId) => limits;
    }

    private sealed class ThrowingAskPolicy : IAskHumanPolicy
    {
        public AskHumanLimits For(string projectId) => throw new InvalidOperationException("policy store down");
    }

    private (Drake drake, TaskTracker tracker) NewDrake(IEscalationDispositionPolicy? policy = null, bool withDecisions = true,
        IAskHumanPolicy? askPolicy = null)
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId,
            pendingDecisions: withDecisions ? _decisions : null,
            dispositionPolicy: policy,
            askHumanPolicy: askPolicy,
            onDecisionRequired: (_, d) => _raised.Add(d),
            onDecisionResolved: (_, d) => _resolved.Add(d));
        return (drake, tracker);
    }

    private static EscalationAlert Alert(TaskRecord task, EscalationType type = EscalationType.WrongAgentType) => new()
    {
        ProjectId = ProjectId, TaskId = task.Id, AgentType = "csharp", Type = type, Summary = "Wrong agent for this"
    };

    private static TaskRecord Working(TaskTracker tracker, string text = "[api-1] Pick the storage engine")
    {
        var task = tracker.AddTask(text);
        tracker.UpdateTask(task, TaskStatus.Working, "csharp");
        return task;
    }

    [Fact]
    public async Task An_escalation_chosen_for_a_person_parks_the_task_and_raises_a_decision_card()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired, TimeSpan.FromHours(2)));
        var task = Working(tracker);

        await drake.HandleEscalationAsync(Alert(task));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        var stored = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;
        stored.Source.Should().Be(PendingDecisionSource.Escalation);
        stored.Escalation!.Type.Should().Be(EscalationType.WrongAgentType);
        stored.Timeout.Should().Be(TimeSpan.FromHours(2));

        var card = _raised.Should().ContainSingle().Subject;
        var metadata = PendingDecisionNotification.ToMetadata(card);
        metadata[PendingDecisionNotification.RequiresResponse].Should().Be("true");
        metadata[PendingDecisionNotification.DecisionId].Should().Be(stored.Id);
        metadata[PendingDecisionNotification.TaskId].Should().Be(task.Id);
        metadata[PendingDecisionNotification.EscalationType].Should().Be("WrongAgentType");
        metadata[PendingDecisionNotification.ResponseSchema].Should().Contain(PendingDecisionNotification.HandleAutomatically);
    }

    [Fact]
    public async Task By_default_escalations_keep_their_automatic_routes()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);

        await drake.HandleEscalationAsync(Alert(task));

        task.Status.Should().Be(TaskStatus.Unassigned, "WrongAgentType resets the task, as before");
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        _raised.Should().BeEmpty();
    }

    [Fact]
    public async Task An_explicit_automatic_disposition_overrides_the_policy()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);

        await drake.HandleEscalationAsync(Alert(task), EscalationDisposition.AutoResolve);

        task.Status.Should().Be(TaskStatus.Unassigned);
        _raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_timed_out_escalation_is_not_parked_again_by_the_policy()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired, TimeSpan.FromMinutes(5)));
        var task = Working(tracker);
        tracker.SetError(task, "picked the wrong agent");
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;

        await drake.ExpirePendingDecisionsAsync(decision.CreatedAt.AddHours(1));

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.ErrorMessage.Should().BeNull("the automatic route ran (WrongAgentType clears the error), not a bare unpark");
        (await _decisions.GetUnresolvedForTaskAsync(task.Id)).Should().BeNull();
        _resolved.Should().ContainSingle(d => d.Id == decision.Id && d.ResolutionKind == PendingDecisionResolution.TimedOut);
    }

    [Fact]
    public async Task An_escalation_for_a_task_already_parked_leaves_it_parked_with_one_decision()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);
        await drake.HandleEscalationAsync(Alert(task));

        await drake.HandleEscalationAsync(Alert(task, EscalationType.NeedsSplit));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Without_a_decision_store_the_escalation_falls_through_to_its_automatic_route()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired), withDecisions: false);
        var task = Working(tracker);

        await drake.HandleEscalationAsync(Alert(task));

        task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task An_answer_resumes_the_task_and_is_recorded_once()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;

        (await drake.ResolvePendingDecisionAsync(decision.Id, "Use the python agent instead")).Should().Be(DecisionAnswerResult.Resolved);

        task.Status.Should().Be(TaskStatus.Unassigned);
        drake.GetUnassignedTasks().Select(t => t.Task.Id).Should().Contain(task.Id);
        var answered = (await _decisions.GetResolvedForTaskAsync(task.Id)).Should().ContainSingle().Subject;
        answered.Resolution.Should().Be("Use the python agent instead");
        answered.ResolutionKind.Should().Be(PendingDecisionResolution.Answered);
        _resolved.Should().ContainSingle(d => d.Id == decision.Id);

        (await drake.ResolvePendingDecisionAsync(decision.Id, "again")).Should().Be(DecisionAnswerResult.AlreadyResolved);
    }

    [Fact]
    public async Task An_answer_after_the_timeout_is_refused()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired, TimeSpan.FromMinutes(5)));
        var task = Working(tracker);
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;
        await drake.ExpirePendingDecisionsAsync(decision.CreatedAt.AddHours(1));

        (await drake.ResolvePendingDecisionAsync(decision.Id, "too late")).Should().Be(DecisionAnswerResult.AlreadyResolved);
    }

    [Fact]
    public async Task Handle_it_automatically_runs_the_escalations_automatic_route()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);
        tracker.SetError(task, "picked the wrong agent");
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;

        (await drake.ResolvePendingDecisionAsync(decision.Id, PendingDecisionNotification.HandleAutomatically)).Should().Be(DecisionAnswerResult.Resolved);

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.ErrorMessage.Should().BeNull("WrongAgentType's route clears the error; a plain answer would keep it");
    }

    [Fact]
    public async Task A_decision_too_large_to_store_parks_nothing_and_the_task_keeps_its_state()
    {
        // TASK-167: as with no store, the caller keeps its automatic path
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => drake.EndRun(task.Id, run));
        var huge = new PendingDecision
        {
            Source = PendingDecisionSource.AskHuman,
            Question = new string('x', DraCode.KoboldLair.Data.Repositories.Sql.SqlPendingDecisionRepository.MaxPayloadBytes + 1)
        };

        (await drake.ParkTaskAsync(task, huge)).Should().BeFalse();

        task.Status.Should().Be(TaskStatus.Working);
        run.IsCancellationRequested.Should().BeFalse();
        drake.EndRun(task.Id, run);
    }

    [Fact]
    public async Task Parking_a_task_cancels_its_running_Kobolds_run()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => drake.EndRun(task.Id, run));

        await drake.ParkTaskAsync(task, new PendingDecision { Source = PendingDecisionSource.AskHuman, Question = "?" });

        run.IsCancellationRequested.Should().BeTrue();
        drake.EndRun(task.Id, run);
    }

    [Fact]
    public async Task An_answer_for_another_projects_decision_is_refused()
    {
        var (drake, _) = NewDrake();
        var foreign = new PendingDecision { ProjectId = "other-project", TaskId = "t-x", Question = "?" };
        await _decisions.CreateAsync(foreign);

        (await drake.ResolvePendingDecisionAsync(foreign.Id, "yes")).Should().Be(DecisionAnswerResult.NotFound);
        (await _decisions.GetByIdAsync(foreign.Id))!.ResolutionKind.Should().BeNull();
    }

    [Fact]
    public async Task With_no_Drake_alive_an_answer_is_stored_for_reconcile_to_apply()
    {
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(_config), Path.Combine(_dir, "user-settings.json"));
        var factory = new DrakeFactory(_kobolds, providers, _config, NullLoggerFactory.Instance, pendingDecisions: _decisions);
        var decision = new PendingDecision { ProjectId = ProjectId, TaskId = "t-1", Question = "?" };
        await _decisions.CreateAsync(decision);

        (await factory.ResolvePendingDecisionAsync("other-project", decision.Id, "yes")).Should().Be(DecisionAnswerResult.NotFound);
        (await factory.ResolvePendingDecisionAsync(ProjectId, decision.Id, "yes")).Should().Be(DecisionAnswerResult.Resolved);
        (await factory.ResolvePendingDecisionAsync(ProjectId, decision.Id, "again")).Should().Be(DecisionAnswerResult.AlreadyResolved);
        (await _decisions.GetByIdAsync(decision.Id))!.Resolution.Should().Be("yes");
    }

    [Fact]
    public async Task Two_escalations_at_once_park_the_task_on_one_decision()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => drake.HandleEscalationAsync(Alert(task)))));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle();
        _raised.Should().ContainSingle();
    }

    [Fact]
    public async Task A_parked_task_absorbs_an_escalation_the_policy_would_resolve_automatically()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        await drake.ParkTaskAsync(task, new PendingDecision { Source = PendingDecisionSource.AskHuman, Question = "?" });

        await drake.HandleEscalationAsync(Alert(task));

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "a late escalation must not reset a task its person is deciding on");
    }

    [Fact]
    public async Task Handle_it_automatically_answered_while_no_Drake_ran_is_applied_when_one_starts()
    {
        var tracker = new TaskTracker();
        var task = Working(tracker);
        tracker.SetError(task, "picked the wrong agent");
        var (parker, _) = (new Drake(_kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId, pendingDecisions: _decisions,
            dispositionPolicy: new FixedPolicy(EscalationDisposition.HumanDecisionRequired)), 0);
        await parker.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;

        // The Drake is gone; the answer is stored directly
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(_config), Path.Combine(_dir, "user-settings.json"));
        var factory = new DrakeFactory(_kobolds, providers, _config, NullLoggerFactory.Instance, pendingDecisions: _decisions)
        {
            OnDecisionResolved = (_, d) => _resolved.Add(d)
        };
        (await factory.ResolvePendingDecisionAsync(ProjectId, decision.Id, PendingDecisionNotification.HandleAutomatically))
            .Should().Be(DecisionAnswerResult.Resolved);
        _resolved.Should().ContainSingle(d => d.Id == decision.Id, "the card is retired even with no Drake running");

        // A Drake starts on the same tasks and reconciles
        var restarted = new Drake(_kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId, pendingDecisions: _decisions);
        await restarted.ReconcilePendingDecisionsAsync();

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.ErrorMessage.Should().BeNull("the escalation's automatic route ran on reconcile");
    }

    // --- ask_human (TASK-021) ---------------------------------------------------------------------

    private static AskHumanQuestion Question(params string[] options) =>
        new("Which database?", options, AllowFreeText: options.Length == 0, Context: "the spec names neither");

    [Fact]
    public async Task A_question_waits_for_the_decision_gates_timeout()
    {
        var gate = new DecisionGate(_ => new DecisionGatePolicy { DecisionTimeoutMinutes = 45 });
        var (drake, tracker) = NewDrake(askPolicy: gate);
        var task = Working(tracker);

        var outcome = await drake.AskHumanAsync(task, Question("SQLite", "Postgres"));

        outcome.Parked.Should().BeTrue();
        (await _decisions.GetByIdAsync(outcome.DecisionId!))!.Timeout.Should().Be(TimeSpan.FromMinutes(45),
            "TASK-023: a question times out after the project's minutes");
    }

    [Fact]
    public async Task The_decision_gate_parks_a_critical_tasks_escalation_and_leaves_a_normal_ones_automatic()
    {
        var gate = new DecisionGate(_ => new DecisionGatePolicy { PersonDecidesFromPriority = GatePriority.Critical, DecisionTimeoutMinutes = 30 });
        var (drake, tracker) = NewDrake(gate);
        var critical = Working(tracker, "[core-1] Set up the database");
        critical.Priority = TaskPriority.Critical;
        var normal = Working(tracker, "[ui-1] Draw the list");

        await drake.HandleEscalationAsync(Alert(critical));
        await drake.HandleEscalationAsync(Alert(normal));

        critical.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await _decisions.GetUnresolvedForTaskAsync(critical.Id))!.Timeout.Should().Be(TimeSpan.FromMinutes(30));
        normal.Status.Should().NotBe(TaskStatus.AwaitingHumanDecision, "a Normal task's escalation keeps its automatic route");
        (await _decisions.GetUnresolvedForTaskAsync(normal.Id)).Should().BeNull();
    }

    [Fact]
    public async Task An_empty_decision_gate_keeps_every_escalation_automatic_as_before()
    {
        var gate = new DecisionGate(_ => DecisionGatePolicy.Effective(null, null));
        var (drake, tracker) = NewDrake(gate, askPolicy: gate);
        var task = Working(tracker);
        task.Priority = TaskPriority.Critical;

        await drake.HandleEscalationAsync(Alert(task));

        task.Status.Should().NotBe(TaskStatus.AwaitingHumanDecision, "FEATURE-029 D4: no policy means today's behaviour");
        (await _decisions.GetUnresolvedForTaskAsync(task.Id)).Should().BeNull();
        _raised.Should().BeEmpty();
        var asked = await drake.AskHumanAsync(task, Question());
        (await _decisions.GetByIdAsync(asked.DecisionId!))!.Timeout.Should().BeNull("questions wait until answered, as before");
    }

    [Fact]
    public async Task Asking_parks_the_task_on_a_question_without_cancelling_the_run()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        using var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        // A run stops when cancelled; an escalation does not wait for it here (TASK-269)
        drake.RunStopWait = TimeSpan.Zero;
        run.Token.Register(() => drake.EndRun(task.Id, run));

        var outcome = await drake.AskHumanAsync(task, Question("SQLite", "Postgres"));

        outcome.Parked.Should().BeTrue();
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        run.IsCancellationRequested.Should().BeFalse("the run stops at its next turn boundary, not mid-turn");
        var stored = (await _decisions.GetByIdAsync(outcome.DecisionId!))!;
        stored.Source.Should().Be(PendingDecisionSource.AskHuman);
        stored.Timeout.Should().BeNull();
        var metadata = PendingDecisionNotification.ToMetadata(_raised.Should().ContainSingle().Subject);
        metadata[PendingDecisionNotification.Question].Should().Be("Which database?");
        metadata[PendingDecisionNotification.Context].Should().Be("the spec names neither");
        metadata[PendingDecisionNotification.ResponseSchema].Should().Contain("Postgres").And.Contain("choice");
        drake.EndRun(task.Id, run);
    }

    [Fact]
    public async Task The_question_cap_counts_every_question_the_task_asked()
    {
        var (drake, tracker) = NewDrake(askPolicy: new FixedAskPolicy(new AskHumanLimits(MaxQuestionsPerTask: 1)));
        var task = Working(tracker);
        var first = await drake.AskHumanAsync(task, Question());
        await drake.ResolvePendingDecisionAsync(first.DecisionId!, "Postgres");

        var second = await drake.AskHumanAsync(task, Question());

        second.Parked.Should().BeFalse();
        second.Refusal.Should().Contain("limit");
        task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_policy_that_disallows_asking_stores_nothing()
    {
        var (drake, tracker) = NewDrake(askPolicy: new FixedAskPolicy(new AskHumanLimits(Allow: false)));
        var task = Working(tracker);

        (await drake.AskHumanAsync(task, Question())).Parked.Should().BeFalse();

        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().BeEmpty();
        task.Status.Should().Be(TaskStatus.Working);
    }

    [Fact]
    public async Task A_failing_policy_is_read_as_allow_with_no_cap()
    {
        var (drake, tracker) = NewDrake(askPolicy: new ThrowingAskPolicy());
        var task = Working(tracker);

        (await drake.AskHumanAsync(task, Question())).Parked.Should().BeTrue();
    }

    [Fact]
    public async Task Without_a_decision_store_asking_is_refused()
    {
        var (drake, tracker) = NewDrake(withDecisions: false);
        var task = Working(tracker);

        var outcome = await drake.AskHumanAsync(task, Question());

        outcome.Parked.Should().BeFalse();
        task.Status.Should().Be(TaskStatus.Working);
    }

    [Fact]
    public async Task An_answer_that_is_not_one_of_the_options_is_refused_and_the_question_stays_open()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        var asked = await drake.AskHumanAsync(task, Question("SQLite", "Postgres"));

        (await drake.ResolvePendingDecisionAsync(asked.DecisionId!, "MySQL")).Should().Be(DecisionAnswerResult.InvalidAnswer);
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await _decisions.GetUnresolvedForTaskAsync(task.Id)).Should().NotBeNull();

        (await drake.ResolvePendingDecisionAsync(asked.DecisionId!, " Postgres ")).Should().Be(DecisionAnswerResult.Resolved);
        (await _decisions.GetResolvedForTaskAsync(task.Id)).Single().Resolution.Should().Be("Postgres");
        task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task Handle_it_automatically_as_free_text_to_a_question_is_just_an_answer()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        var asked = await drake.AskHumanAsync(task, Question());

        (await drake.ResolvePendingDecisionAsync(asked.DecisionId!, PendingDecisionNotification.HandleAutomatically))
            .Should().Be(DecisionAnswerResult.Resolved);

        (await _decisions.GetResolvedForTaskAsync(task.Id)).Single().Resolution.Should().Be(PendingDecisionNotification.HandleAutomatically);
        task.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_free_text_answer_is_stored_verbatim()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        var asked = await drake.AskHumanAsync(task, Question());

        (await drake.ResolvePendingDecisionAsync(asked.DecisionId!, "  the one in the monorepo  ")).Should().Be(DecisionAnswerResult.Resolved);

        (await _decisions.GetResolvedForTaskAsync(task.Id)).Single().Resolution.Should().Be("  the one in the monorepo  ");
    }

    [Fact]
    public async Task With_no_Drake_alive_an_invalid_choice_is_still_refused()
    {
        var decision = new PendingDecision
        {
            ProjectId = ProjectId, TaskId = "t-1", Source = PendingDecisionSource.AskHuman,
            Question = Question("SQLite", "Postgres").ToJson()
        };
        await _decisions.CreateAsync(decision);
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(_config), Path.Combine(_dir, "user-settings.json"));
        var factory = new DrakeFactory(_kobolds, providers, _config, NullLoggerFactory.Instance, pendingDecisions: _decisions);

        (await factory.ResolvePendingDecisionAsync(ProjectId, decision.Id, "MySQL")).Should().Be(DecisionAnswerResult.InvalidAnswer);
        (await factory.ResolvePendingDecisionAsync(ProjectId, decision.Id, "SQLite")).Should().Be(DecisionAnswerResult.Resolved);
    }

    [Fact]
    public void The_analyzer_and_pre_analysis_agents_have_no_ask_human_tool()
    {
        var provider = new Birko.AI.Providers.OllamaProvider("m1", "http://localhost:1");
        var options = new Birko.AI.AgentOptions { WorkingDirectory = _dir };

        new DraCode.KoboldLair.Agents.WyvernAgent(provider, options).Tools.Select(t => t.Name).Should().NotContain("ask_human");
        new DraCode.KoboldLair.Agents.WyrmPreAnalysisAgent(provider, options).Tools.Select(t => t.Name).Should().NotContain("ask_human");
    }

    // --- answers on resume (TASK-022) -------------------------------------------------------------

    [Fact]
    public async Task A_summoned_Kobold_hears_the_tasks_answers_oldest_first_and_not_an_open_question()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        var choice = await drake.AskHumanAsync(task, Question("SQLite", "Postgres"));
        (await drake.ResolvePendingDecisionAsync(choice.DecisionId!, " Postgres ")).Should().Be(DecisionAnswerResult.Resolved);
        var free = await drake.AskHumanAsync(task, Question());
        (await drake.ResolvePendingDecisionAsync(free.DecisionId!, "  whatever is in the monorepo  ")).Should().Be(DecisionAnswerResult.Resolved);
        var open = await drake.AskHumanAsync(task, Question());

        var kobold = (await drake.SummonKoboldAsync(task, "csharp"))!;

        kobold.HumanAnswers.Select(a => a.DecisionId).Should().Equal(choice.DecisionId, free.DecisionId);
        kobold.HumanAnswers[0].Answer.Should().Be("Postgres", "a choice arrives as the option's own text");
        kobold.HumanAnswers[1].Answer.Should().Be("  whatever is in the monorepo  ", "free text arrives verbatim");
        kobold.HumanAnswers.Should().NotContain(a => a.DecisionId == open.DecisionId);
        kobold.HumanAnswers[0].ToMessage().Should().StartWith(HumanAnswer.TagFor(choice.DecisionId!))
            .And.Contain("A person answered").And.Contain("Their answer: Postgres");
    }

    [Fact]
    public async Task A_timed_out_escalation_tells_the_Kobold_nobody_answered_and_what_was_done_instead()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired, TimeSpan.FromMinutes(5)));
        var task = Working(tracker);
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;
        await drake.ExpirePendingDecisionsAsync(decision.CreatedAt.AddHours(1));

        var answer = (await drake.LoadHumanAnswersAsync(task.Id)).Should().ContainSingle().Subject;

        answer.TimedOut.Should().BeTrue();
        answer.Answer.Should().BeNull();
        answer.AutomaticOutcome.Should().Contain("Reassigned from csharp to coding", "the automatic route's own result is stored for the agent (TASK-258: a new agent type)");
        answer.ToMessage().Should().Contain("no answer, timed out").And.Contain("handled automatically")
            .And.NotContain("Their");
    }

    [Fact]
    public async Task A_persons_instructions_on_an_escalation_reach_the_Kobold()
    {
        var (drake, tracker) = NewDrake(new FixedPolicy(EscalationDisposition.HumanDecisionRequired));
        var task = Working(tracker);
        await drake.HandleEscalationAsync(Alert(task));
        var decision = (await _decisions.GetUnresolvedForTaskAsync(task.Id))!;
        await drake.ResolvePendingDecisionAsync(decision.Id, "Use the python agent instead");

        var answer = (await drake.LoadHumanAnswersAsync(task.Id)).Should().ContainSingle().Subject;

        answer.ToMessage().Should().Contain("A person reviewed your escalation (WrongAgentType: Wrong agent for this)")
            .And.Contain("Their instructions: Use the python agent instead");
    }

    [Fact]
    public async Task An_unreadable_decision_store_holds_the_task_rather_than_running_it_without_its_answers()
    {
        var (drake, tracker) = NewDrake();
        var task = Working(tracker);
        tracker.UpdateTask(task, TaskStatus.Unassigned, null);
        // Not a missing table: Birko reads that as empty by design. A file that is no database fails the read.
        SqliteConnection.ClearAllPools();
        await File.WriteAllTextAsync(Path.Combine(_dir, "koboldlair.db"), new string('x', 4096));

        (await drake.SummonKoboldAsync(task, "csharp")).Should().BeNull();
        task.Status.Should().Be(TaskStatus.Unassigned, "the task waits for a cycle that can read its answers");
    }

    [Fact]
    public async Task Without_a_decision_store_a_Kobold_hears_no_answers()
    {
        var (drake, tracker) = NewDrake(withDecisions: false);
        var task = Working(tracker);

        (await drake.LoadHumanAnswersAsync(task.Id)).Should().BeEmpty();
    }
}
