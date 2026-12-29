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
