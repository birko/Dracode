using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-339 (CR-42): the route of an escalation is <see cref="EscalationRouter"/>'s, out of <c>Drake.cs</c> and its
/// partial files. Called directly here: an escalation on a finished task is dropped; one on a running task holds it
/// until its run stops and then returns it to the queue, and a second one meanwhile is dropped; the gate's person route
/// parks the task, and a parked task absorbs a late escalation; a task whose attempts are used up goes to a person before
/// any model is asked; the attempt history keeps its newest entries; Dragon hears how each escalation ended. Refinement,
/// reassignment and proposals keep their own suites (<c>TaskRefinementTests</c>, <c>TaskReassignmentTests</c>,
/// <c>ProposalApprovalTests</c>), as do holds and budgets through Drake (<c>EscalationToHumanTests</c>,
/// <c>AttemptBudgetTests</c>).
/// </summary>
public class EscalationRouterTests : IAsyncLifetime
{
    private const string ProjectId = "proj-router";
    private string _dir = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;
    private readonly List<(EscalationAlert Alert, string Resolution)> _notified = new();

    private sealed class Route(EscalationDisposition disposition) : IEscalationDispositionPolicy
    {
        public EscalationRoute Choose(EscalationAlert alert, TaskRecord? task) => new(disposition);
    }

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-router-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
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

    private (EscalationRouter Router, Drake Drake, TaskTracker Tracker) NewRouter(
        EscalationDisposition disposition = EscalationDisposition.AutoResolve)
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama", projectId: ProjectId,
            pendingDecisions: _decisions, dispositionPolicy: new Route(disposition),
            onEscalationNotify: (_, alert, resolution) => _notified.Add((alert, resolution)));
        return (new EscalationRouter(drake), drake, tracker);
    }

    private static TaskRecord InStatus(TaskTracker tracker, string text, TaskStatus status)
    {
        var task = tracker.AddTask(text);
        tracker.UpdateTask(task, status, "csharp");
        return task;
    }

    private static EscalationAlert Alert(TaskRecord task, EscalationType type = EscalationType.WrongApproach) => new()
    {
        ProjectId = ProjectId, TaskId = task.Id, AgentType = "csharp", Type = type, Summary = "The approach does not work"
    };

    [Fact]
    public async Task An_escalation_on_a_finished_task_is_dropped_and_nobody_hears_of_it()
    {
        var (router, _, tracker) = NewRouter(EscalationDisposition.HumanDecisionRequired);
        var done = InStatus(tracker, "[api-1] Built", TaskStatus.Done);
        var alert = Alert(done);

        await router.HandleEscalationAsync(alert);

        alert.Status.Should().Be(EscalationStatus.Resolved);
        alert.Resolution.Should().StartWith("Dropped: the task was already Done");
        done.Status.Should().Be(TaskStatus.Done);
        _notified.Should().BeEmpty();
    }

    [Fact]
    public void Only_a_task_with_a_run_is_held_and_by_one_escalation_at_a_time()
    {
        var (router, drake, tracker) = NewRouter();
        var running = InStatus(tracker, "[api-1] Running", TaskStatus.Working);
        var idle = InStatus(tracker, "[api-2] Not running", TaskStatus.Unassigned);
        drake.BeginRun(running.Id, new CancellationTokenSource());
        var first = Alert(running);

        router.HoldForEscalation(first).Should().BeTrue();
        router.HoldForEscalation(first).Should().BeTrue("the escalation holding it still holds it");
        router.HoldForEscalation(Alert(running)).Should().BeFalse("another escalation holds it");
        router.HoldForEscalation(Alert(idle)).Should().BeFalse("a task with no run is not held");
        router.IsHeld(running.Id).Should().BeTrue();
        router.IsHeld(idle.Id).Should().BeFalse();
    }

    [Fact]
    public async Task A_held_task_is_settled_once_its_run_stops_and_then_returns_to_the_queue()
    {
        var (router, drake, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Running", TaskStatus.Working);
        var run = new CancellationTokenSource();
        drake.BeginRun(task.Id, run);
        drake.RunStopWait = TimeSpan.FromSeconds(10);
        var alert = Alert(task);

        var settling = router.HandleEscalationAsync(alert);
        await Task.Delay(300);
        settling.IsCompleted.Should().BeFalse("it waits for the run to reach its turn boundary");
        router.IsHeld(task.Id).Should().BeTrue();
        drake.EndRun(task.Id, run);
        await settling;

        run.IsCancellationRequested.Should().BeFalse("the run stopped by itself in time");
        router.IsHeld(task.Id).Should().BeFalse();
        task.Status.Should().Be(TaskStatus.Unassigned);
        alert.Resolution.Should().Be("Planner not available for plan revision");
    }

    [Fact]
    public async Task A_second_escalation_while_one_holds_the_task_is_dropped()
    {
        var (router, drake, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Running", TaskStatus.Working);
        drake.BeginRun(task.Id, new CancellationTokenSource());
        router.HoldForEscalation(Alert(task));
        var second = Alert(task, EscalationType.NeedsSplit);

        await router.HandleEscalationAsync(second);

        second.Resolution.Should().StartWith("Dropped: another escalation on the task is being settled");
        _notified.Should().BeEmpty();
    }

    [Fact]
    public async Task The_gates_person_route_parks_the_task_and_a_late_escalation_is_absorbed()
    {
        var (router, _, tracker) = NewRouter(EscalationDisposition.HumanDecisionRequired);
        var task = InStatus(tracker, "[api-1] Unsure", TaskStatus.Working);
        var first = Alert(task);
        var late = Alert(task, EscalationType.NeedsSplit);

        await router.HandleEscalationAsync(first);
        await router.HandleEscalationAsync(late);

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        first.Status.Should().Be(EscalationStatus.InProgress, "it waits on the person");
        late.Resolution.Should().Be("Already awaiting a human decision");
        (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_parked_task_absorbs_a_late_escalation_even_where_the_gate_would_route_it_automatically()
    {
        var (router, drake, tracker) = NewRouter(EscalationDisposition.AutoResolve);
        var task = InStatus(tracker, "[api-1] Waits on a person", TaskStatus.Working);
        await drake.ParkTaskAsync(task, new PendingDecision
        {
            Disposition = EscalationDisposition.HumanDecisionRequired, Source = PendingDecisionSource.AskHuman,
            Question = "Which greeting?"
        });
        var late = Alert(task);

        await router.HandleEscalationAsync(late);

        late.Resolution.Should().Be("Already awaiting a human decision", "no automatic route runs under an open decision");
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
    }

    [Fact]
    public async Task A_task_with_no_attempts_left_goes_to_a_person_before_any_model_is_asked()
    {
        var (router, _, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Tried enough", TaskStatus.Working);
        task.AutomaticAttempts = new VerificationConfiguration().MaxAutomaticAttempts;
        var alert = Alert(task);

        await router.HandleEscalationAsync(alert);

        alert.Resolution.Should().Be("Automatic attempts used up: the task went to a person");
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        var card = (await _decisions.GetUnresolvedForProjectAsync(ProjectId)).Should().ContainSingle().Subject;
        Drake.IsAttemptBudgetCard(card).Should().BeTrue();
        _notified.Should().BeEmpty("the budget card is the person's notice");
    }

    [Fact]
    public async Task An_acceptance_reopens_revision_counts_no_second_attempt_and_its_budget_is_not_checked()
    {
        var (router, _, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Reopened", TaskStatus.Working);
        task.AutomaticAttempts = new VerificationConfiguration().MaxAutomaticAttempts;
        var alert = Alert(task);
        alert.Summary = Drake.AcceptanceReopenSummary + "Export refresh is not declared.";

        await router.HandleEscalationAsync(alert, EscalationDisposition.AutoResolve);

        alert.Resolution.Should().Be("Planner not available for plan revision", "the reopen counted its own attempt");
        task.Status.Should().Be(TaskStatus.Working);
    }

    [Fact]
    public void The_attempt_history_keeps_its_newest_entries()
    {
        var (router, _, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Busy", TaskStatus.Working);

        for (var i = 1; i <= Drake.AttemptHistoryKept + 3; i++)
            router.CountAttempt(task, $"attempt {i}");

        task.AutomaticAttempts.Should().Be(Drake.AttemptHistoryKept + 3);
        task.AttemptHistory.Should().HaveCount(Drake.AttemptHistoryKept);
        task.AttemptHistory[0].Should().Be("4. attempt 4");
        task.AttemptHistory[^1].Should().Be($"{Drake.AttemptHistoryKept + 3}. attempt {Drake.AttemptHistoryKept + 3}");
        router.AttemptsLeft(task).Should().BeFalse("23 is past the default budget of 8");
    }

    [Fact]
    public async Task Dragon_hears_how_an_automatic_escalation_ended()
    {
        var (router, _, tracker) = NewRouter();
        var task = InStatus(tracker, "[api-1] Wrong approach", TaskStatus.Unassigned);
        var alert = Alert(task);

        await router.HandleEscalationAsync(alert, EscalationDisposition.AutoResolve);

        alert.Status.Should().Be(EscalationStatus.Resolved);
        _notified.Should().ContainSingle().Which.Resolution.Should().Be("Planner not available for plan revision");
    }
}
