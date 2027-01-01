using System.Diagnostics;
using Birko.AI;
using Birko.AI.Orchestration.Models;
using Birko.VersionControl.Git;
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
/// TASK-286 (CR-8, CR-9, CR-10): every way a task finishes goes through the same completion path.
/// <list type="bullet">
/// <item>CR-8: orphan recovery set a task whose plan had completed to Done directly, with no WAL entry, no verification,
/// no handoff note and no commit, so its uncommitted work went into a later task's <c>git add -A</c>. It now finishes
/// like a live run.</item>
/// <item>CR-9: a failed commit set the task Failed directly, with no WAL entry and no error category, so a git problem
/// was retried as transient. It now goes through the WAL as a permanent error.</item>
/// <item>CR-10: the WAL replay demoted every Done whose task had no commit SHA. That caught a crash after the commit but
/// before the save, and every Done of a project without git. A landed commit is now in the WAL, and a project with no
/// repository keeps its Done.</item>
/// </list>
/// </summary>
public class CompletionPathTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _repo = null!;
    private GitService _git = null!;
    private KoboldFactory _kobolds = null!;
    private KoboldPlanService _plans = null!;
    private const string ProjectId = "proj-complete";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_complete_{Guid.NewGuid():N}");
        _repo = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(Path.Combine(_repo, "tasks"));
        _git = new GitService();
        (await _git.InitRepositoryAsync(_repo)).Should().BeTrue("the tests need git");
        await File.WriteAllTextAsync(Path.Combine(_repo, "README.md"), "# proj");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-m", "init");

        var db = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await db.InitializeAsync();
        _kobolds = new KoboldFactory(db, NullLoggerFactory.Instance, new KoboldLairConfiguration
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
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "proj", OwnerId = "o", Paths = { Output = _repo } });
        _plans = new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
        return Task.CompletedTask;
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return output;
    }

    private string TaskFile => Path.Combine(_repo, "tasks", "backend-tasks.md");

    private Drake NewDrake(TaskTracker tracker, bool git = true) =>
        new(_kobolds, tracker, TaskFile, "ollama", projectId: ProjectId, planService: _plans, gitService: git ? _git : null);

    private async Task<TaskRecord> OrphanWithCompletedPlan(TaskTracker tracker)
    {
        var task = tracker.AddTask("[api-1] Write the users endpoint (src/users.ts)");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        await _plans.SavePlanAsync(new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = task.Id, TaskDescription = task.Task, Status = PlanStatus.Completed,
            Steps = [new ImplementationStep { Index = 1, Title = "Users endpoint", Status = StepStatus.Completed }]
        });
        await _plans.FlushPlanAsync(ProjectId, task.Id);
        // Kobolds write in the project's workspace/, where the verification steps run
        Directory.CreateDirectory(Path.Combine(_repo, "workspace", "src"));
        await File.WriteAllTextAsync(Path.Combine(_repo, "workspace", "src", "users.ts"), "export const users = [];");
        return task;
    }

    private static bool PosixShell => !VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase);

    // --- CR-8: orphan recovery ----------------------------------------------------------------------

    [Fact]
    public async Task An_orphaned_task_whose_plan_completed_is_committed_as_it_is_marked_done()
    {
        var tracker = new TaskTracker();
        var task = await OrphanWithCompletedPlan(tracker);
        var drake = NewDrake(tracker);

        await drake.RecoverOrphanedTasksAsync();

        task.Status.Should().Be(TaskStatus.Done);
        task.CommitSha.Should().NotBeNullOrEmpty("its work is committed as its own");
        Git(_repo, "log", "-1", "--format=%B").Should().Contain($"Task-Id: {task.Id}").And.Contain("Agent-Type: typescript");
        Git(_repo, "status", "--porcelain").Should().NotContain("users.ts", "nothing is left for a later task's commit");
    }

    [Fact]
    public async Task An_orphaned_task_whose_critical_step_fails_is_reopened_not_done()
    {
        if (!PosixShell) return;
        var tracker = new TaskTracker();
        var task = await OrphanWithCompletedPlan(tracker);
        var drake = NewDrake(tracker);
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new WyrmRecommendation
            {
                VerificationSteps =
                [
                    new VerificationStepDefinition
                    {
                        CheckType = "build", Command = "echo 'error TS2304: Cannot find name Foo' >&2; exit 2",
                        Priority = "Critical", SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Type check"
                    }
                ]
            });

        await drake.RecoverOrphanedTasksAsync();

        task.Status.Should().Be(TaskStatus.Unassigned);
        task.AcceptanceAttempts.Should().Be(1);
        task.Task.Should().Contain("Cannot find name Foo");
        task.CommitSha.Should().BeNull();
    }

    [Theory]
    [InlineData("critical", 1)]
    [InlineData(" CRITICAL ", 1)]
    [InlineData("High", 0)]
    public async Task A_critical_step_runs_after_a_task_however_Wyrm_writes_the_word(string priority, int failures)
    {
        if (!PosixShell) return;
        var tracker = new TaskTracker();
        var task = await OrphanWithCompletedPlan(tracker);
        var drake = NewDrake(tracker);
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new WyrmRecommendation
            {
                VerificationSteps = [new VerificationStepDefinition { CheckType = "build", Command = "exit 2", Priority = priority,
                    SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Type check" }]
            });

        (await drake._completion.PostTaskVerificationFailuresAsync(null, task, null)).Should().HaveCount(failures);
    }

    [Fact]
    public async Task A_task_cancelled_while_a_critical_step_ran_is_not_reopened_by_its_failure()
    {
        if (!PosixShell) return;
        var tracker = new TaskTracker();
        var task = await OrphanWithCompletedPlan(tracker);
        var drake = NewDrake(tracker);
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new WyrmRecommendation
            {
                VerificationSteps = [new VerificationStepDefinition { CheckType = "build", Command = "exit 2", Priority = "Critical",
                    SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Type check" }]
            });
        tracker.UpdateTask(task, TaskStatus.Cancelled, "typescript");

        (await drake._completion.PassesPostTaskVerificationAsync(task, null, null)).Should().BeFalse();

        task.Status.Should().Be(TaskStatus.Cancelled);
        task.AcceptanceAttempts.Should().Be(0);
    }

    // --- CR-9: a failed commit ----------------------------------------------------------------------

    [Fact]
    public async Task A_failed_commit_fails_the_task_as_a_permanent_error()
    {
        // A pre-commit hook that refuses every commit
        var hook = Path.Combine(_repo, ".git", "hooks", "pre-commit");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Write the users endpoint (src/users.ts)");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        Directory.CreateDirectory(Path.Combine(_repo, "src"));
        await File.WriteAllTextAsync(Path.Combine(_repo, "src", "users.ts"), "export const users = [];");
        var drake = NewDrake(tracker);
        var kobold = _kobolds.CreateKobold("ollama", "typescript", new AgentOptions { WorkingDirectory = _repo }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);

        await drake.SyncTaskFromKoboldAsync(kobold);

        task.Status.Should().Be(TaskStatus.Failed);
        task.CommitFailed.Should().BeTrue();
        task.ErrorMessage.Should().StartWith("git commit failed");
        task.ErrorCategory.Should().Be(nameof(ErrorClassifier.ErrorCategory.Permanent), "a rerun meets the same repository");
        task.NextRetryAt.Should().BeNull();
    }

    // --- TASK-394: a finished rerun ------------------------------------------------------------------

    /// <summary>A Kobold that finished <paramref name="task"/> in its own worktree, a clean repository beside the project's.</summary>
    private async Task<(Kobold Kobold, string Worktree)> FinishedInWorktree(TaskRecord task)
    {
        var worktree = Path.Combine(_dir, "worktree");
        if (!Directory.Exists(worktree))
        {
            Directory.CreateDirectory(worktree);
            (await _git.InitRepositoryAsync(worktree)).Should().BeTrue();
            await File.WriteAllTextAsync(Path.Combine(worktree, "README.md"), "# proj");
            Git(worktree, "add", "-A");
            Git(worktree, "commit", "-m", "init");
        }
        var kobold = _kobolds.CreateKobold("ollama", "typescript", new AgentOptions { WorkingDirectory = worktree }, projectId: ProjectId);
        kobold.AssignTask(Guid.Parse(task.Id), task.Task, ProjectId);
        typeof(Kobold).GetProperty(nameof(Kobold.Status))!.SetValue(kobold, KoboldStatus.Done);
        return (kobold, worktree);
    }

    private static TaskRecord WorkingTask(TaskTracker tracker)
    {
        var task = tracker.AddTask("[api-1] Write the users endpoint (src/users.ts)");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        return task;
    }

    [Fact]
    public async Task A_run_that_changed_nothing_fails_and_the_retry_that_commits_is_no_longer_reported_uncommitted()
    {
        var tracker = new TaskTracker();
        var task = WorkingTask(tracker);
        var drake = NewDrake(tracker);
        var (first, worktree) = await FinishedInWorktree(task);
        await drake.SyncTaskFromKoboldAsync(first, worktree);
        task.Status.Should().Be(TaskStatus.Failed, "nothing says the work was ever done");
        task.CommitFailed.Should().BeTrue();

        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        await File.WriteAllTextAsync(Path.Combine(worktree, "users.ts"), "export const users = [];");
        await drake.SyncTaskFromKoboldAsync((await FinishedInWorktree(task)).Kobold, worktree);

        task.Status.Should().Be(TaskStatus.Done);
        task.CommitSha.Should().NotBeNullOrEmpty();
        task.CommitFailed.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]   // its own commit, from an earlier run
    [InlineData(false)]  // its fix task's
    public async Task A_rerun_with_nothing_left_to_change_is_done_when_the_work_is_already_committed(bool own)
    {
        var tracker = new TaskTracker();
        var task = WorkingTask(tracker);
        task.CommitFailed = true;
        if (own)
        {
            task.CommitSha = "abc123";
        }
        else
        {
            var fix = tracker.AddTask("[fix-1] Fix what made it fail");
            fix.FixesTaskId = task.Id;
            tracker.UpdateTask(fix, TaskStatus.Done, "typescript");
        }
        var (kobold, worktree) = await FinishedInWorktree(task);

        await NewDrake(tracker).SyncTaskFromKoboldAsync(kobold, worktree);

        task.Status.Should().Be(TaskStatus.Done);
        task.CommitFailed.Should().BeFalse();
    }

    [Fact]
    public async Task A_rerun_with_no_changes_still_fails_while_its_fix_task_is_open()
    {
        var tracker = new TaskTracker();
        var task = WorkingTask(tracker);
        tracker.AddTask("[fix-1] Fix what made it fail").FixesTaskId = task.Id;
        var (kobold, worktree) = await FinishedInWorktree(task);

        await NewDrake(tracker).SyncTaskFromKoboldAsync(kobold, worktree);

        task.Status.Should().Be(TaskStatus.Failed);
    }

    [Fact]
    public async Task Recovery_with_nothing_left_to_commit_clears_the_failed_commit()
    {
        var tracker = new TaskTracker();
        var task = WorkingTask(tracker);
        task.CommitFailed = true;
        var (_, worktree) = await FinishedInWorktree(task);

        await NewDrake(tracker)._completion.CommitTaskCompletionAsync(null, task, worktree);

        task.CommitFailed.Should().BeFalse();
    }

    // --- CR-10: the WAL replay ----------------------------------------------------------------------

    /// <summary>The file says Working; the WAL holds what came after it before the crash.</summary>
    private async Task<TaskRecord> CrashedAfter(params Func<TaskRecord, WalEntry>[] entries)
    {
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Write the users endpoint");
        tracker.UpdateTask(task, TaskStatus.Working, "typescript");
        await tracker.SaveToFileAsync(TaskFile);
        using var wal = new TaskStateWal(TaskFile);
        foreach (var entry in entries)
            await wal.AppendAsync(entry(task));
        return task;
    }

    private static WalEntry DoneEntry(TaskRecord t) => new(DateTime.UtcNow, t.Id, "Working", "Done", "typescript");

    private async Task<TaskRecord> Replayed(TaskRecord task, bool git)
    {
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(TaskFile);
        NewDrake(tracker, git);
        return tracker.GetTaskById(task.Id)!;
    }

    [Fact]
    public async Task A_done_whose_commit_landed_before_the_crash_stays_done_with_its_commit()
    {
        var task = await CrashedAfter(DoneEntry,
            t => new WalEntry(DateTime.UtcNow, t.Id, "Done", "Done", "typescript", CommitSha: "abc123"));

        var replayed = await Replayed(task, git: true);

        replayed.Status.Should().Be(TaskStatus.Done);
        replayed.CommitSha.Should().Be("abc123");
    }

    [Fact]
    public async Task A_replayed_commit_replaces_the_one_of_the_attempt_before_and_its_failure()
    {
        var task = await CrashedAfter(DoneEntry,
            t => new WalEntry(DateTime.UtcNow, t.Id, "Done", "Done", "typescript", CommitSha: "new456"));
        var saved = new TaskTracker();
        await saved.LoadFromFileAsync(TaskFile);
        saved.GetTaskById(task.Id)!.CommitSha = "old123";
        saved.GetTaskById(task.Id)!.CommitFailed = true;
        await saved.SaveToFileAsync(TaskFile);

        var replayed = await Replayed(task, git: true);

        replayed.CommitSha.Should().Be("new456");
        replayed.CommitFailed.Should().BeFalse();
    }

    [Fact]
    public async Task A_project_without_git_keeps_a_replayed_done()
    {
        var task = await CrashedAfter(DoneEntry);

        (await Replayed(task, git: false)).Status.Should().Be(TaskStatus.Done, "such a project never has a commit");
    }

    [Fact]
    public async Task A_done_with_no_commit_in_a_git_project_is_still_demoted_for_a_rerun()
    {
        var task = await CrashedAfter(DoneEntry);

        var replayed = await Replayed(task, git: true);

        replayed.Status.Should().Be(TaskStatus.Failed, "the crash came before the commit");
    }

    [Fact]
    public async Task A_replayed_done_drops_the_error_of_the_attempt_before()
    {
        // TASK-373 (SH-10): the file still says "Retry 1/5 - …" when the server dies before the save
        var task = await CrashedAfter(DoneEntry);
        var saved = new TaskTracker();
        await saved.LoadFromFileAsync(TaskFile);
        saved.GetTaskById(task.Id)!.ErrorMessage = "Retry 1/5 - Previous error: connection reset by peer";
        await saved.SaveToFileAsync(TaskFile);

        var replayed = await Replayed(task, git: false);

        replayed.Status.Should().Be(TaskStatus.Done);
        replayed.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task A_replayed_error_keeps_the_category_it_was_written_with()
    {
        var task = await CrashedAfter(t => new WalEntry(DateTime.UtcNow, t.Id, "Working", "Failed", "typescript",
            "git commit failed. Code may exist in the worktree", ErrorCategory: "Permanent"));

        var replayed = await Replayed(task, git: true);

        replayed.Status.Should().Be(TaskStatus.Failed);
        replayed.ErrorCategory.Should().Be("Permanent");
    }
}
