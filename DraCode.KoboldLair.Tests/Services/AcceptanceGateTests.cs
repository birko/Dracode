using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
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
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-337 (CR-42): a finished task's acceptance gate is <see cref="AcceptanceGate"/>'s, out of <c>Drake.cs</c>. Called
/// directly here: the check passes a task that kept its promises and leaves Done to its caller; a broken promise
/// reopens it (an automatic attempt), past <c>MaxAcceptanceReopens</c> it fails with a fix task when no person can be
/// asked, and a person's note always reopens it; fix tasks stand once per task and kind, their rounds rerun a fixed
/// task or hand back one with no attempts left, and the one most work waits on ranks first; a review answer marks a
/// parked task Done or sends it back. The paths through Drake stay covered by <c>TaskAcceptanceGateTests</c>,
/// <c>FixTaskTests</c> and <c>AttemptBudgetTests</c>.
/// </summary>
public class AcceptanceGateTests : IAsyncLifetime
{
    private const string ProjectId = "proj-gate";
    private const string AuthTask =
        "[api-1] Create authentication service (src/services/AuthService.ts). " +
        "Exports: AuthService class with login(email, password): Promise<TokenPair>, refresh(token): Promise<TokenPair>";

    private string _dir = null!;
    private string _workspace = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"kl-acceptance-gate-{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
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

    private (AcceptanceGate Gate, TaskTracker Tracker) NewGate(bool decisions = true)
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama", projectId: ProjectId,
            pendingDecisions: decisions ? _decisions : null,
            acceptance: new VerificationConfiguration { TaskAcceptanceEnabled = true, MaxAcceptanceReopens = 2 });
        return (new AcceptanceGate(drake), tracker);
    }

    private void WriteAuthService(bool withRefresh) =>
        Write("src/services/AuthService.ts",
            "export class AuthService {\n  login(email, password) {}\n" + (withRefresh ? "  refresh(token) {}\n" : "") + "}\n");

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_workspace, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private Kobold FinishedIn(TaskRecord task)
    {
        var kobold = _kobolds.CreateKobold("ollama", "csharp", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        return kobold;
    }

    private static TaskRecord InStatus(TaskTracker tracker, string text, TaskStatus status)
    {
        var task = tracker.AddTask(text);
        tracker.UpdateTask(task, status, "csharp");
        return task;
    }

    [Fact]
    public async Task A_task_that_kept_its_promises_passes_and_its_caller_writes_Done()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Working);
        WriteAuthService(withRefresh: true);

        (await gate.PassesAcceptanceAsync(task, FinishedIn(task), null)).Should().BeTrue();

        task.Status.Should().Be(TaskStatus.Working, "Done is the completion pipeline's to write");
        task.AcceptanceAttempts.Should().Be(0);
        tracker.GetAllTasks().Should().ContainSingle("nothing is filed for a task that passed");
    }

    [Fact]
    public async Task A_broken_promise_reopens_the_task_with_the_finding_named_as_one_automatic_attempt()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Working);
        WriteAuthService(withRefresh: false);

        (await gate.PassesAcceptanceAsync(task, FinishedIn(task), null)).Should().BeFalse();

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AcceptanceAttempts.Should().Be(1);
        task.AutomaticAttempts.Should().Be(1);
        task.Task.Should().Contain(TaskAcceptanceService.ReopenNotePrefix).And.Contain("refresh");
    }

    [Fact]
    public async Task Past_the_reopen_limit_with_no_person_to_ask_the_task_fails_with_a_critical_acceptance_fix_task()
    {
        var (gate, tracker) = NewGate(decisions: false);
        var task = InStatus(tracker, AuthTask, TaskStatus.Working);
        task.AcceptanceAttempts = 2;

        await gate.ReopenOrEscalateAsync(task, ["Export refresh is not declared in src/services/AuthService.ts."], null);

        task.Status.Should().Be(TaskStatus.Failed);
        task.ErrorMessage.Should().StartWith(ErrorClassifier.AcceptanceFailurePrefix);
        var fix = tracker.GetAllTasks().Should().ContainSingle(t => t.FixesTaskId == task.Id).Subject;
        fix.FixKind.Should().Be("acceptance");
        fix.Priority.Should().Be(TaskPriority.Critical, "a missing export is critical");
    }

    [Fact]
    public async Task A_task_cancelled_during_its_checks_is_not_failed_when_its_card_cannot_be_raised()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Cancelled);
        task.AcceptanceAttempts = 2;

        await gate.ReopenOrEscalateAsync(task, ["Export refresh is not declared."], null);

        task.Status.Should().Be(TaskStatus.Cancelled);
        tracker.GetAllTasks().Should().ContainSingle("no fix task is filed for it");
    }

    [Fact]
    public async Task A_task_cancelled_while_its_reopen_was_planned_stays_cancelled()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Cancelled);

        await gate.ReopenOrEscalateAsync(task, ["Export refresh is not declared."], null);

        task.Status.Should().Be(TaskStatus.Cancelled);
    }

    [Fact]
    public async Task A_persons_note_reopens_the_task_past_the_limit_and_counts_no_automatic_attempt()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Verify);
        task.AcceptanceAttempts = 2;

        await gate.ReopenOrEscalateAsync(task, ["A person rejected the finished work: add the logout"], null, byPerson: true);

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AcceptanceAttempts.Should().Be(3);
        task.AutomaticAttempts.Should().Be(0);
    }

    [Fact]
    public async Task An_automatic_reopen_with_no_attempts_left_waits_on_a_person_and_is_not_reopened()
    {
        var (gate, tracker) = NewGate();
        var task = InStatus(tracker, AuthTask, TaskStatus.Working);
        task.AutomaticAttempts = new VerificationConfiguration().MaxAutomaticAttempts;

        await gate.ReopenOrEscalateAsync(task, ["Export refresh is not declared."], null);

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        task.AcceptanceAttempts.Should().Be(0);
        task.Task.Should().NotContain(TaskAcceptanceService.ReopenNotePrefix);
    }

    [Fact]
    public async Task A_fix_task_stands_once_per_task_and_kind_and_an_advisory_one_names_the_task_it_tidies()
    {
        var (gate, tracker) = NewGate();
        var failed = InStatus(tracker, "[api-1] Build the store (depends on: db-1)", TaskStatus.Failed);

        var fix = await gate.FileFixTaskAsync(failed, "failure", "it keeps failing");
        (await gate.FileFixTaskAsync(failed, "failure", "again")).Should().BeNull("one fix per task and kind stands");
        var tidy = await gate.FileFixTaskAsync(failed, AcceptanceGate.AdvisoryFixKind, "[comments] stale: x", TaskPriority.Low);

        fix!.FixesTaskId.Should().Be(failed.Id);
        fix.Priority.Should().Be(failed.Priority);
        fix.Task.Should().NotContain("[api-1]").And.NotContain("depends on", "a fix never reads as the failed task");
        tidy!.Priority.Should().Be(TaskPriority.Low);
        tidy.Task.Should().Contain(TaskAcceptanceService.TidiedTaskMarker + "Build the store");
    }

    [Fact]
    public async Task The_fix_rounds_rerun_a_task_whose_fix_is_done_and_hand_back_one_with_no_attempts_left()
    {
        var (gate, tracker) = NewGate();
        var rerun = InStatus(tracker, "[a-1] Rerun me", TaskStatus.Failed);
        rerun.RetryCount = 5;
        var spent = InStatus(tracker, "[b-1] Spent", TaskStatus.Failed);
        spent.AutomaticAttempts = new VerificationConfiguration().MaxAutomaticAttempts;
        foreach (var failed in new[] { rerun, spent })
            tracker.UpdateTask((await gate.FileFixTaskAsync(failed, "failure", "x"))!, TaskStatus.Done, "csharp");

        var (reopened, handedBack) = gate.ReopenFixedTasks();

        reopened.Should().BeTrue();
        rerun.Status.Should().Be(TaskStatus.Unassigned);
        rerun.RetryCount.Should().Be(0);
        rerun.AutomaticAttempts.Should().Be(1, "the rerun is an automatic attempt");
        handedBack.Should().ContainSingle().Which.Should().BeSameAs(spent);
        spent.Status.Should().Be(TaskStatus.Failed);
    }

    [Fact]
    public async Task A_fix_tasks_impact_is_how_many_tasks_wait_on_the_task_it_fixes_directly_or_through_others()
    {
        var (gate, tracker) = NewGate();
        var lonely = InStatus(tracker, "[a-1] Lonely", TaskStatus.Failed);
        var busy = InStatus(tracker, "[b-1] Busy", TaskStatus.Failed);
        tracker.AddTask("[b-2] Uses b-1 (depends on: b-1)");
        tracker.AddTask("[b-3] Uses b-2 (depends on: b-2)");
        var plain = tracker.AddTask("[c-1] Plain work");
        var lonelyFix = await gate.FileFixTaskAsync(lonely, "failure", "x");
        var busyFix = await gate.FileFixTaskAsync(busy, "failure", "y");
        var all = tracker.GetAllTasks();

        gate.FixImpact(busyFix!, all).Should().Be(2);
        gate.FixImpact(lonelyFix!, all).Should().Be(0);
        gate.FixImpact(plain, all).Should().Be(0, "only a fix task has an impact");
    }

    [Fact]
    public async Task An_approved_review_marks_the_parked_task_done_and_a_task_no_longer_parked_is_left_alone()
    {
        var (gate, tracker) = NewGate();
        var parked = InStatus(tracker, AuthTask, TaskStatus.Verify);
        var moved = InStatus(tracker, "[api-2] Moved on", TaskStatus.Working);
        var approve = new PendingDecision { Source = PendingDecisionSource.Approval, Resolution = "Approve — looks right" };

        await gate.ApplyReviewAsync(parked, approve);
        await gate.ApplyReviewAsync(moved, approve);

        parked.Status.Should().Be(TaskStatus.Done);
        moved.Status.Should().Be(TaskStatus.Working);
    }

    [Fact]
    public async Task A_rejected_review_reopens_the_task_with_the_persons_note()
    {
        var (gate, tracker) = NewGate();
        var parked = InStatus(tracker, AuthTask, TaskStatus.Verify);

        await gate.ApplyReviewAsync(parked,
            new PendingDecision { Source = PendingDecisionSource.Approval, Resolution = "Reject: the logout is missing" });

        parked.Status.Should().Be(TaskStatus.Unassigned);
        parked.Task.Should().Contain("A person rejected the finished work").And.Contain("the logout is missing");
    }
}
