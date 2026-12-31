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
/// TASK-338 (CR-42): a task waiting on a person is <see cref="DecisionParking"/>'s, out of <c>Drake.cs</c>. Called
/// directly here: parking stores the decision first and raises its card once, a review parks in verify, and with no
/// store nothing is parked; reconciling makes the tasks agree with the store; an expired decision falls back and
/// unparks; an answer is checked against its question, recorded once, and unparks; <c>ask_human</c> keeps to the
/// project's policy and cap; a task hears its own answers and its dependencies'; an overturn reopens a finished task.
/// The paths through Drake stay covered by <c>ParkedTaskDrakeTests</c>, <c>EscalationToHumanTests</c>,
/// <c>AskHumanChainTests</c>, <c>DependentTaskAnswersTests</c> and <c>AgentAnswerReviewTests</c>.
/// </summary>
public class DecisionParkingTests : IAsyncLifetime
{
    private const string ProjectId = "proj-parking";
    private string _dir = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;
    private readonly List<PendingDecision> _raised = new();
    private readonly List<PendingDecision> _resolved = new();
    private Drake _drake = null!; // the Drake of the last NewParking

    private sealed class Limits(AskHumanLimits limits) : IAskHumanPolicy
    {
        public AskHumanLimits For(string projectId) => limits;
    }

    private static readonly AskHumanQuestion Greeting =
        new("Which greeting language?", ["English", "Slovak"], AllowFreeText: false, Context: "the spec leaves it open",
            Recommended: "English", RecommendationReason: "the rest of the UI is English");

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-parking-{Guid.NewGuid():N}");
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

    private (DecisionParking Parking, TaskTracker Tracker) NewParking(bool store = true, IAskHumanPolicy? askHuman = null,
        string area = "backend")
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", $"{area}-tasks.md"), "ollama", projectId: ProjectId,
            pendingDecisions: store ? _decisions : null, askHumanPolicy: askHuman,
            onDecisionRequired: (_, d) => _raised.Add(d), onDecisionResolved: (_, d) => _resolved.Add(d));
        _drake = drake;
        return (new DecisionParking(drake), tracker);
    }

    private static TaskRecord Working(TaskTracker tracker, string text, params string[] dependsOn)
    {
        var task = tracker.AddTask(text, dependencies: dependsOn.ToList());
        tracker.UpdateTask(task, TaskStatus.Working, "csharp");
        return task;
    }

    private static PendingDecision Escalation(string question = "WrongApproach: two ways to do it") => new()
    {
        Disposition = EscalationDisposition.HumanDecisionRequired, Source = PendingDecisionSource.Escalation, Question = question
    };

    [Fact]
    public async Task Parking_stores_the_decision_first_parks_the_task_and_raises_its_card_once()
    {
        var (parking, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Build the store");
        var decision = Escalation();

        (await parking.ParkTaskAsync(task, decision)).Should().BeTrue();
        (await parking.ParkTaskAsync(task, Escalation("again"))).Should().BeFalse("a parked task is not parked twice");

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        var stored = await _decisions.GetByIdAsync(decision.Id);
        stored!.TaskId.Should().Be(task.Id);
        stored.ProjectId.Should().Be(ProjectId, "stored under the Drake's project");
        _raised.Should().ContainSingle().Which.Id.Should().Be(decision.Id);
    }

    [Fact]
    public async Task A_review_parks_in_verify_and_with_no_store_nothing_is_parked()
    {
        var (parking, tracker) = NewParking();
        var review = Working(tracker, "[api-1] Build the store");
        await parking.ParkTaskAsync(review, new PendingDecision
        {
            Disposition = EscalationDisposition.HumanDecisionRequired, Source = PendingDecisionSource.Approval, Question = "Approve?"
        });

        var (storeless, other) = NewParking(store: false);
        var kept = Working(other, "[api-2] Build the cache");

        review.Status.Should().Be(TaskStatus.Verify);
        (await storeless.ParkTaskAsync(kept, Escalation())).Should().BeFalse();
        kept.Status.Should().Be(TaskStatus.Working, "the caller keeps its automatic path");
    }

    [Fact]
    public async Task Reconciling_parks_a_task_the_store_says_waits_and_returns_one_with_no_open_decision()
    {
        var (parking, tracker) = NewParking();
        var waits = Working(tracker, "[api-1] Waits on a person");
        await _decisions.CreateAsync(new PendingDecision
        {
            ProjectId = ProjectId, TaskId = waits.Id, Source = PendingDecisionSource.AskHuman,
            Disposition = EscalationDisposition.HumanDecisionRequired, Question = Greeting.ToJson()
        });
        var stale = tracker.AddTask("[api-2] Parked in a file that lagged");
        tracker.UpdateTask(stale, TaskStatus.AwaitingHumanDecision, "csharp");

        await parking.ReconcilePendingDecisionsAsync();

        waits.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        stale.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Fact]
    public async Task A_decision_past_its_timeout_times_out_unparks_the_task_and_says_so()
    {
        var (parking, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Build the store");
        var decision = Escalation();
        decision.Timeout = TimeSpan.FromMinutes(5);
        await parking.ParkTaskAsync(task, decision);

        (await parking.ExpirePendingDecisionsAsync(DateTime.UtcNow.AddMinutes(10))).Should().Be(1);
        (await parking.ExpirePendingDecisionsAsync(DateTime.UtcNow.AddMinutes(20))).Should().Be(0, "it expires once");

        task.Status.Should().Be(TaskStatus.Unassigned);
        (await _decisions.GetByIdAsync(decision.Id))!.ResolutionKind.Should().Be(PendingDecisionResolution.TimedOut);
        _resolved.Should().ContainSingle().Which.ResolutionKind.Should().Be(PendingDecisionResolution.TimedOut);
    }

    [Fact]
    public async Task An_answer_must_fit_its_question_is_recorded_once_and_returns_the_task_to_the_queue()
    {
        var (parking, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Greet the user");
        var asked = await parking.AskHumanAsync(task, Greeting);

        (await parking.ResolvePendingDecisionAsync(asked.DecisionId!, "German")).Should().Be(DecisionAnswerResult.InvalidAnswer);
        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision, "an answer its question refuses leaves it open");
        (await parking.ResolvePendingDecisionAsync(asked.DecisionId!, "2")).Should().Be(DecisionAnswerResult.Resolved);
        (await parking.ResolvePendingDecisionAsync(asked.DecisionId!, "English")).Should().Be(DecisionAnswerResult.AlreadyResolved);
        (await parking.ResolvePendingDecisionAsync("no-such-decision", "English")).Should().Be(DecisionAnswerResult.NotFound);

        task.Status.Should().Be(TaskStatus.Unassigned);
        (await _decisions.GetByIdAsync(asked.DecisionId!))!.Resolution.Should().Be("Slovak", "stored as the option's text");
        _resolved.Should().ContainSingle();
    }

    [Fact]
    public async Task A_decision_of_another_area_is_not_found_by_this_one()
    {
        var (backend, backendTasks) = NewParking(area: "backend");
        var (frontend, _) = NewParking(area: "frontend");
        var asked = await backend.AskHumanAsync(Working(backendTasks, "[api-1] Greet"), Greeting);

        (await frontend.ResolvePendingDecisionAsync(asked.DecisionId!, "English")).Should().Be(DecisionAnswerResult.NotFound);
    }

    [Fact]
    public async Task Asking_keeps_to_the_projects_policy_and_its_question_cap_and_parks_without_cancelling_the_run()
    {
        var (forbidden, forbiddenTasks) = NewParking(askHuman: new Limits(new AskHumanLimits(Allow: false)));
        (await forbidden.AskHumanAsync(Working(forbiddenTasks, "[api-1] Greet"), Greeting)).Refusal
            .Should().Be("this project does not let agents ask");

        var (capped, tracker) = NewParking(askHuman: new Limits(new AskHumanLimits(MaxQuestionsPerTask: 1)));
        var task = Working(tracker, "[api-2] Greet");
        var run = new CancellationTokenSource();
        _drake.BeginRun(task.Id, run); // as the Drake's executor registers each run
        var first = await capped.AskHumanAsync(task, Greeting);
        first.Parked.Should().BeTrue();
        run.IsCancellationRequested.Should().BeFalse();
        await capped.ResolvePendingDecisionAsync(first.DecisionId!, "English");

        (await capped.AskHumanAsync(task, Greeting)).Refusal.Should().Be("the question limit for this task (1) is reached");
    }

    [Fact]
    public async Task A_task_hears_its_own_answers_and_what_a_person_told_the_tasks_it_depends_on()
    {
        var (parking, tracker) = NewParking();
        var asker = Working(tracker, "[api-1] Choose the greeting");
        var dependent = Working(tracker, "[api-2] Greet in the chosen language", "api-1");
        var asked = await parking.AskHumanAsync(asker, Greeting);
        await parking.ResolvePendingDecisionAsync(asked.DecisionId!, "Slovak");

        var own = (await parking.LoadHumanAnswersAsync(asker.Id))!;
        var inherited = (await parking.LoadHumanAnswersAsync(dependent.Id))!;
        var (storeless, _) = NewParking(store: false);

        own.Should().ContainSingle().Which.FromTask.Should().BeNull();
        inherited.Should().ContainSingle().Which.FromTask.Should().Be("[api-1] Choose the greeting");
        inherited[0].Answer.Should().Be("Slovak");
        (await storeless.LoadHumanAnswersAsync(asker.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_overturned_answer_reopens_a_finished_task_and_one_this_area_does_not_hold_is_refused()
    {
        var (parking, tracker) = NewParking();
        var done = tracker.AddTask("[api-1] Greet");
        tracker.UpdateTask(done, TaskStatus.Done, "csharp");
        var overturned = new PendingDecision
        {
            ProjectId = ProjectId, TaskId = done.Id, Source = PendingDecisionSource.AskHuman, Question = Greeting.ToJson(),
            Resolution = "Slovak", AgentAnswer = "English", AnsweredBy = QuestionLevel.Supervisor,
            ResolutionKind = PendingDecisionResolution.Answered, ResolvedAt = DateTime.UtcNow
        };
        await _decisions.CreateAsync(overturned);

        (await parking.ApplyOverturnAsync(overturned)).Should().BeTrue();
        (await parking.ApplyOverturnAsync(new PendingDecision { TaskId = "not-here" })).Should().BeFalse();

        done.Status.Should().Be(TaskStatus.Unassigned);
    }

    [Theory]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.Cancelled)]
    public async Task A_finished_or_cancelled_task_is_not_parked(TaskStatus status)
    {
        var (parking, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Greet");
        tracker.UpdateTask(task, status, "csharp");

        (await parking.ParkTaskAsync(task, Escalation())).Should().BeFalse();

        task.Status.Should().Be(status);
        (await _decisions.GetUnresolvedForTaskAsync(task.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Only_a_task_whose_decision_is_settled_moves_to_another()
    {
        var (parking, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Greet");
        var first = Escalation();
        await parking.ParkTaskAsync(task, first);

        (await parking.ParkTaskAsync(task, Escalation("next"), replaceSettled: true)).Should().BeFalse("the first is still open");
        await _decisions.ResolveAsync(first.Id, PendingDecisionResolution.Answered, "x", DateTime.UtcNow);
        (await parking.ParkTaskAsync(task, Escalation("next"), replaceSettled: true)).Should().BeTrue();

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        (await _decisions.GetUnresolvedForTaskAsync(task.Id))!.Question.Should().Be("next");
    }

    [Fact]
    public async Task A_cancel_waits_for_a_park_in_progress()
    {
        var (_, tracker) = NewParking();
        var task = Working(tracker, "[api-1] Greet");
        var parked = new TaskCompletionSource<bool>();
        var parking = _drake._parking.WhileNotParkingAsync(() => parked.Task);

        var cancel = _drake.CancelTaskAsync(task.Id, null);
        await Task.Delay(50);
        cancel.IsCompleted.Should().BeFalse();
        task.Status.Should().Be(TaskStatus.Working);
        parked.SetResult(true);
        await parking;

        (await cancel).Outcome.Should().Be(TaskCancelOutcome.Cancelled);
    }

    [Fact]
    public async Task Unparking_returns_only_a_parked_task_to_the_queue()
    {
        var (parking, tracker) = NewParking();
        var parked = Working(tracker, "[api-1] Parked");
        await parking.ParkTaskAsync(parked, Escalation());
        var moved = Working(tracker, "[api-2] Already moved on");

        await parking.UnparkAsync(parked);
        await parking.UnparkAsync(moved);

        parked.Status.Should().Be(TaskStatus.Unassigned);
        moved.Status.Should().Be(TaskStatus.Working);
    }
}
