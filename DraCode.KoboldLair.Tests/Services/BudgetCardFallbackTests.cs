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
/// TASK-317: a task that used its automatic attempts waits on a budget card (TASK-288). Answered with no Drake holding
/// the task, the answer is only stored, and the Drake's reconcile on its next start unparked the task generically: the
/// count was not cleared, so the next attempt went straight back to a card, and "Handle it automatically" reran it rather
/// than failing it. The reconcile now answers a budget card as its Drake would.
/// </summary>
public class BudgetCardFallbackTests : IAsyncLifetime
{
    private const int Limit = 2;
    private const string ProjectId = "proj-budget-fallback";
    private string _dir = null!;
    private SqlProjectRepository _projects = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_budgetfallback_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_dir, "tasks"));
        var db = Path.Combine(_dir, "koboldlair.db");
        _projects = new SqlProjectRepository(db);
        await _projects.InitializeAsync();
        _decisions = new SqlPendingDecisionRepository(db);
        await _decisions.InitializeAsync();
        _kobolds = new KoboldFactory(_projects, NullLoggerFactory.Instance, new KoboldLairConfiguration { ProjectsPath = _dir });
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>A task whose automatic attempts are used up, parked on its budget card by a finished fix's rerun.</summary>
    private async Task<(Drake Drake, TaskRecord Task, PendingDecision Card)> TaskOnABudgetCard()
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "tasks", "backend-tasks.md"), "ollama",
            projectId: ProjectId, pendingDecisions: _decisions,
            acceptance: new VerificationConfiguration { MaxAutomaticAttempts = Limit });
        var task = tracker.AddTask("[api-1] Build the store");
        task.AutomaticAttempts = Limit;

        tracker.UpdateTask(task, TaskStatus.Failed, "python");
        task.ErrorMessage = "Permanent: syntax error";
        var fix = await drake.FileFixTaskAsync(task, "failure", "it keeps failing");
        await Task.Delay(5);
        tracker.UpdateTask(fix!, TaskStatus.Done, "python");
        await drake.ReopenFixedTasksAsync();

        task.Status.Should().Be(TaskStatus.AwaitingHumanDecision);
        var card = await _decisions.GetUnresolvedForTaskAsync(task.Id);
        Drake.IsAttemptBudgetCard(card!).Should().BeTrue();
        return (drake, task, card!);
    }

    [Fact]
    public async Task Instructions_given_with_no_Drake_clear_the_count_and_rerun_the_task_when_its_Drake_starts()
    {
        var (drake, task, card) = await TaskOnABudgetCard();

        // What DrakeFactory's fallback does when no Drake holds the task: the answer is stored, nothing more
        (await _decisions.ResolveAsync(card.Id, PendingDecisionResolution.Answered, "Use SQLite, not Postgres", DateTime.UtcNow))
            .Should().BeTrue();
        await drake.ReconcilePendingDecisionsAsync();

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AutomaticAttempts.Should().Be(0, "a person's instructions start the count afresh, as the card says");
        task.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Handle_it_automatically_given_with_no_Drake_fails_the_task_for_good_when_its_Drake_starts()
    {
        var (drake, task, card) = await TaskOnABudgetCard();

        (await _decisions.ResolveAsync(card.Id, PendingDecisionResolution.Answered,
            PendingDecisionNotification.HandleAutomatically, DateTime.UtcNow)).Should().BeTrue();
        await drake.ReconcilePendingDecisionsAsync();

        task.Status.Should().Be(TaskStatus.Failed, "the card says so: \"Handle it automatically\" stops the task");
        task.ErrorMessage.Should().StartWith(ErrorClassifier.AttemptsSpentPrefix);
    }
}
