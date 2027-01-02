using Birko.AI;
using Birko.AI.Models;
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
/// TASK-285 (CR-7): a finished task whose Critical verification step (Wyrm's build or type check) fails is not Done. The
/// failure used to be logged as "task remains Done" and the task was committed, so tasks depending on it started on a
/// broken workspace. Now the step's output reopens the task through the acceptance check's route and attempt count,
/// whether or not the acceptance check is on; a step naming a file not written yet still does not fail it (TASK-277).
/// </summary>
public class PostTaskVerificationGateTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _workspace = null!;
    private SqlPendingDecisionRepository _decisions = null!;
    private KoboldFactory _kobolds = null!;
    private const string ProjectId = "proj-verify";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_verifygate_{Guid.NewGuid():N}");
        _workspace = Path.Combine(_dir, "workspace");
        Directory.CreateDirectory(_workspace);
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
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static bool PosixShell => !VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase);

    private const string BrokenBuild = "echo 'error TS2304: Cannot find name Foo' >&2; exit 2";

    /// <summary>A Drake whose project's Wyrm recommendation has one Critical step, <paramref name="command"/>.</summary>
    private (Drake drake, TaskTracker tracker) NewDrake(string command, bool acceptance, int maxReopens = 2, bool checkOn = true)
    {
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId,
            pendingDecisions: _decisions,
            acceptance: acceptance ? new VerificationConfiguration { TaskAcceptanceEnabled = checkOn, MaxAcceptanceReopens = maxReopens } : null);
        var recommendation = new WyrmRecommendation
        {
            VerificationSteps =
            [
                new VerificationStepDefinition
                {
                    CheckType = "build", Command = command, Priority = "Critical",
                    SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Type check"
                }
            ]
        };
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, recommendation);
        return (drake, tracker);
    }

    private Kobold Finished(TaskRecord task)
    {
        var kobold = _kobolds.CreateKobold("ollama", "csharp", new AgentOptions { WorkingDirectory = _workspace }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);
        return kobold;
    }

    private static TaskRecord Working(TaskTracker tracker)
    {
        var task = tracker.AddTask("[api-1] Write the users endpoint (src/users.ts)");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        return task;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_task_whose_critical_step_fails_is_reopened_with_the_steps_output_not_done(bool acceptance)
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake(BrokenBuild, acceptance);
        var task = Working(tracker);

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().NotBe(TaskStatus.Done);
        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AcceptanceAttempts.Should().Be(1, "it uses the acceptance check's attempt count");
        task.Task.Should().Contain("Verification step failed: Type check").And.Contain("exit code 2")
            .And.Contain("Cannot find name Foo");
    }

    [Fact]
    public async Task At_the_reopen_cap_a_failing_step_goes_to_a_person_like_an_unmet_promise()
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake(BrokenBuild, acceptance: false, maxReopens: 2);
        var task = Working(tracker);
        task.AcceptanceAttempts = 2;

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().Be(TaskStatus.Verify, "escalated to a person's card");
        task.AcceptanceAttempts.Should().Be(2);
        var card = await _decisions.GetUnresolvedForTaskAsync(task.Id);
        card.Should().NotBeNull();
        PendingDecisionNotification.QuestionText(card!).Should().Contain("Cannot find name Foo");
    }

    /// <summary>TASK-404: with the check off, the limit in the configuration was ignored and 2 used.</summary>
    [Fact]
    public async Task The_configured_reopen_cap_holds_with_the_acceptance_check_off()
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake(BrokenBuild, acceptance: true, maxReopens: 3, checkOn: false);
        var task = Working(tracker);
        task.AcceptanceAttempts = 2;

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        (task.Status, task.AcceptanceAttempts).Should().Be((TaskStatus.Unassigned, 3));

        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().Be(TaskStatus.Verify, "the cap is reached");
    }

    /// <summary>TASK-404: a card raised for a failed step is approved like any other, and its dependents hear the note.</summary>
    [Fact]
    public async Task A_task_escalated_by_a_failing_step_leaves_its_handoff_note()
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake(BrokenBuild, acceptance: false);
        drake.HandoffNotes = new NoteOf("## Interface\n- GET /users");
        var task = Working(tracker);
        task.AcceptanceAttempts = 2;

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().Be(TaskStatus.Verify);
        task.HandoffNote.Should().Contain("GET /users");
    }

    private sealed class NoteOf(string note) : DraCode.KoboldLair.Agents.IHandoffNoteWriter
    {
        public Task<string?> WriteAsync(DraCode.KoboldLair.Services.Checks.TaskCheckInput input, IReadOnlyList<string> stepOutputs,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(note);
    }

    [Fact]
    public async Task A_step_naming_a_file_not_written_yet_still_lets_the_task_be_done()
    {
        var (drake, tracker) = NewDrake("python -m py_compile src/users_page.py", acceptance: false);
        var task = Working(tracker);

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().Be(TaskStatus.Done);
        task.AcceptanceAttempts.Should().Be(0);
    }

    [Fact]
    public async Task A_task_whose_critical_step_passes_is_done()
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake("true", acceptance: false);
        var task = Working(tracker);

        await drake.SyncTaskFromKoboldAsync(Finished(task));

        task.Status.Should().Be(TaskStatus.Done);
        task.AcceptanceAttempts.Should().Be(0);
    }
}
