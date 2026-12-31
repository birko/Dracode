using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using System.Diagnostics;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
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
/// <see cref="WorktreeManager"/> on its own (TASK-341, CR-42): where the project's repository lives, the worktree of a
/// task's feature branch, and the reasons a run's end keeps a worktree (TASK-168) that <c>DrakeWorktreeTests</c> does not
/// reach: a failed commit and a task waiting on a decision.
/// </summary>
public class WorktreeManagerTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _repo = null!;
    private GitService _git = null!;
    private KoboldFactory _kobolds = null!;
    private SqlProjectRepository _projects = null!;
    private const string Branch = "feature/f1-store";

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_wtm_{Guid.NewGuid():N}");
        _repo = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(Path.Combine(_repo, "tasks"));
        _git = new GitService();
        (await _git.InitRepositoryAsync(_repo)).Should().BeTrue("the tests need git");
        await File.WriteAllTextAsync(Path.Combine(_repo, "README.md"), "# proj");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-m", "init");
        (await _git.TryCreateBranchAsync(_repo, Branch)).Should().BeTrue();

        // The feature's branch, as Wyvern records it in the features sidecar
        await File.WriteAllTextAsync(Path.Combine(_repo, "specification.md"), "# proj");
        await File.WriteAllTextAsync(Path.Combine(_repo, "specification.features.json"),
            $$"""{ "features": [ { "id": "f1", "gitBranch": "{{Branch}}" }, { "id": "f2" } ] }""");

        _projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await _projects.InitializeAsync();
        _kobolds = new KoboldFactory(_projects, NullLoggerFactory.Instance, new KoboldLairConfiguration
        {
            ProjectsPath = _dir, DefaultProvider = "ollama",
            Providers = new() { new ProviderConfig { Name = "ollama", Type = "ollama", DefaultModel = "m1", IsEnabled = true,
                RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new() } }
        });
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

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    private (WorktreeManager worktrees, TaskTracker tracker) NewManager(string? projectFolder = null, bool git = true,
        string? projectId = "proj-wtm")
    {
        var (drake, tracker) = NewDrake(projectFolder, git, projectId);
        return (drake._worktrees, tracker);
    }

    private (Drake drake, TaskTracker tracker) NewDrake(string? projectFolder = null, bool git = true, string? projectId = "proj-wtm")
    {
        var folder = projectFolder ?? _repo;
        Directory.CreateDirectory(Path.Combine(folder, "tasks"));
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(folder, "tasks", "backend-tasks.md"), "ollama",
            specificationPath: Path.Combine(folder, "specification.md"), projectId: projectId,
            projectRepository: _projects, gitService: git ? _git : null);
        return (drake, tracker);
    }

    [Fact]
    public async Task A_task_of_a_feature_with_a_branch_gets_that_branchs_worktree()
    {
        var (worktrees, tracker) = NewManager();
        var task = tracker.AddTask("[api-1] Build the store");
        task.FeatureId = "f1";

        var (branch, path) = await worktrees.SetupFeatureBranchWorktreeAsync(task);

        branch.Should().Be(Branch);
        path.Should().NotBeNull();
        Directory.Exists(path).Should().BeTrue();
        (await worktrees.SetupFeatureBranchWorktreeAsync(task)).WorktreePath.Should().Be(path, "the feature's runs share it");
    }

    [Fact]
    public async Task A_task_with_no_feature_or_a_feature_with_no_branch_gets_no_worktree()
    {
        var (worktrees, tracker) = NewManager();
        var none = tracker.AddTask("[api-1] Build the store");
        var unbranched = tracker.AddTask("[api-2] Build the cart");
        unbranched.FeatureId = "f2";

        (await worktrees.SetupFeatureBranchWorktreeAsync(none)).Should().Be(((string?)null, (string?)null));
        (await worktrees.SetupFeatureBranchWorktreeAsync(unbranched)).Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task Without_git_or_a_repository_there_is_no_worktree_and_no_repository()
    {
        var plain = Path.Combine(_dir, "plain");
        var (noRepo, tracker) = NewManager(plain);
        var (noGit, _) = NewManager(git: false);
        var task = tracker.AddTask("[api-1] Build the store");
        task.FeatureId = "f1";

        (await noRepo.SetupFeatureBranchWorktreeAsync(task)).WorktreePath.Should().BeNull();
        (await noGit.SetupFeatureBranchWorktreeAsync(task)).WorktreePath.Should().BeNull();
        (await noRepo.ProjectHasRepositoryAsync()).Should().BeFalse();
        (await noGit.ProjectHasRepositoryAsync()).Should().BeFalse();
        (await NewManager().worktrees.ProjectHasRepositoryAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task The_repository_is_an_imported_projects_source_else_the_folder_above_its_tasks()
    {
        var source = Path.Combine(_dir, "src");
        Directory.CreateDirectory(source);
        var imported = new Project
        {
            Name = "imported", OwnerId = "o", Status = ProjectStatus.InProgress,
            Metadata = { ["IsExistingProject"] = "true", ["SourcePath"] = source }
        };
        await _projects.AddAsync(imported);
        var gone = new Project
        {
            Name = "gone", OwnerId = "o", Status = ProjectStatus.InProgress,
            Metadata = { ["IsExistingProject"] = "true", ["SourcePath"] = Path.Combine(_dir, "missing") }
        };
        await _projects.AddAsync(gone);

        NewManager().worktrees.GetProjectFolder().Should().Be(_repo);
        NewManager(projectId: imported.Id).worktrees.GetProjectFolder().Should().Be(source);
        NewManager(projectId: gone.Id).worktrees.GetProjectFolder().Should().Be(_repo, "a source that is gone is not used");
    }

    /// <summary>One Critical step for the drake's project, which passes only in a folder holding <paramref name="file"/>.</summary>
    /// <remarks>The file is not named whole, or a step run elsewhere would be skipped as not applicable yet (TASK-277).</remarks>
    private static void RequireInFolder(Drake drake, string file) =>
        typeof(Drake).GetField("_wyrmRecommendation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(drake, new DraCode.KoboldLair.Models.Agents.WyrmRecommendation
            {
                VerificationSteps =
                [
                    new() { CheckType = "build", Command = $"ls | grep -q {Path.GetFileNameWithoutExtension(file)}", Priority = "Critical",
                        SuccessCriteria = "exit_code_0", TimeoutSeconds = 60, Description = "Build" }
                ]
            });

    private static bool PosixShell => !VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Critical_steps_run_in_the_folder_the_Kobold_worked_in(bool feature, bool liveKobold)
    {
        if (!PosixShell) return;
        var (drake, tracker) = NewDrake();
        var task = tracker.AddTask("[api-1] Build the store");
        task.FeatureId = feature ? "f1" : null;
        var worktree = (await drake._worktrees.SetupFeatureBranchWorktreeAsync(task)).WorktreePath;
        (worktree != null).Should().Be(feature);
        var code = Path.Combine(worktree ?? _repo, "workspace");
        Directory.CreateDirectory(code);
        await File.WriteAllTextAsync(Path.Combine(code, "storefront.js"), "module.exports = {};");
        var kobold = liveKobold
            ? _kobolds.CreateKobold("ollama", "javascript", new Birko.AI.AgentOptions { WorkingDirectory = code }, projectId: "proj-wtm")
            : null;

        RequireInFolder(drake, "storefront.js");
        (await drake._completion.PostTaskVerificationFailuresAsync(kobold, task, worktree)).Should().BeEmpty("the code is there");

        RequireInFolder(drake, "README.md");
        (await drake._completion.PostTaskVerificationFailuresAsync(kobold, task, worktree))
            .Should().ContainSingle("the repository's root holds that, not the code folder");
    }

    [Fact]
    public async Task Orphan_recovery_finishes_in_the_features_worktree_and_releases_it_once_committed()
    {
        // The completion pipeline takes the worktree from the manager and gives it back (TASK-341)
        var tracker = new TaskTracker();
        var drake = new Drake(_kobolds, tracker, Path.Combine(_repo, "tasks", "backend-tasks.md"), "ollama",
            specificationPath: Path.Combine(_repo, "specification.md"), projectId: "proj-wtm",
            projectRepository: _projects, gitService: _git);
        var task = tracker.AddTask("[api-1] Build the store");
        task.FeatureId = "f1";
        tracker.UpdateTask(task, TaskStatus.Working, "javascript");
        var path = (await drake._worktrees.SetupFeatureBranchWorktreeAsync(task)).WorktreePath!;
        await File.WriteAllTextAsync(Path.Combine(path, "store.js"), "module.exports = {};");

        await drake._completion.CompleteOrphanedTaskAsync(task);

        task.Status.Should().Be(TaskStatus.Done);
        task.CommitSha.Should().NotBeNullOrEmpty("its work is committed on the feature branch");
        Directory.Exists(path).Should().BeFalse("a committed, clean worktree is released");
    }

    // --- TASK-395: a worktree in use is not removed ---------------------------------------------------

    private static TaskRecord TaskOfF1(TaskTracker tracker, string text = "[api-1] Build the store")
    {
        var task = tracker.AddTask(text);
        task.FeatureId = "f1";
        return task;
    }

    /// <summary>A run of the feature in another area, with its own Drake, that starts and ends clean.</summary>
    private async Task<string?> AnotherAreasRunEndsAsync()
    {
        var (other, tracker) = NewManager();
        var task = TaskOfF1(tracker, "[web-1] Build the page");
        var (_, path) = await other.AcquireFeatureWorktreeAsync(task);
        task.Status = TaskStatus.Done;
        return await other.ReleaseWorktreeAsync(task, path);
    }

    [Fact]
    public async Task A_worktree_taken_in_one_area_outlives_a_run_of_another_area()
    {
        var (worktrees, tracker) = NewManager();
        var task = TaskOfF1(tracker);
        var (_, path) = await worktrees.AcquireFeatureWorktreeAsync(task);

        (await AnotherAreasRunEndsAsync()).Should().Contain("another task");

        Directory.Exists(path).Should().BeTrue();
        task.Status = TaskStatus.Done;
        (await worktrees.ReleaseWorktreeAsync(task, path)).Should().BeNull("the last use has ended");
        Directory.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task A_worktree_is_never_removed_between_being_set_up_and_taken()
    {
        var (worktrees, tracker) = NewManager();
        var task = TaskOfF1(tracker);
        task.Status = TaskStatus.Done;
        var (_, first) = await worktrees.AcquireFeatureWorktreeAsync(task);
        Task<(string? BranchName, string? WorktreePath)>? starting = null;
        worktrees.BeforeRemoval = async () =>
        {
            // Another run starts just as this one's worktree is about to go: it has to wait for the removal
            starting = NewManager().worktrees.AcquireFeatureWorktreeAsync(task);
            await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(2)));
        };

        (await worktrees.ReleaseWorktreeAsync(task, first)).Should().BeNull();

        var (_, second) = await starting!;
        Directory.Exists(second).Should().BeTrue("the second run works in it");
        worktrees.BeforeRemoval = null;
        await worktrees.ReleaseWorktreeAsync(task, second);
    }

    [Fact]
    public async Task Orphan_recovery_leaves_the_worktree_to_a_run_of_another_area()
    {
        var (worktrees, tracker) = NewManager();
        var (_, path) = await worktrees.AcquireFeatureWorktreeAsync(TaskOfF1(tracker));
        var (recovering, others) = NewDrake();
        var orphan = TaskOfF1(others, "[web-1] Build the page");
        others.UpdateTask(orphan, TaskStatus.Working, "javascript");
        await File.WriteAllTextAsync(Path.Combine(path!, "page.js"), "module.exports = {};");

        await recovering._completion.CompleteOrphanedTaskAsync(orphan);

        orphan.Status.Should().Be(TaskStatus.Done);
        Directory.Exists(path).Should().BeTrue();
        worktrees.GiveBackWorktree(path);
        (await AnotherAreasRunEndsAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_run_that_could_not_start_no_longer_counts_and_leaves_the_worktree()
    {
        var (drake, tracker) = NewDrake();
        var task = TaskOfF1(tracker);
        var places = new List<IDisposable>();
        while (_kobolds.TryReservePlace("proj-wtm") is { } place)
            places.Add(place);

        (await drake.ExecuteTaskAsync(task, "coding")).Should().BeNull("the project is at its limit");

        var path = Path.Combine(_repo, ".worktrees");
        Directory.GetDirectories(path).Should().ContainSingle("the task is tried again");
        (await AnotherAreasRunEndsAsync()).Should().BeNull("nothing uses it");
        Directory.GetDirectories(path).Should().BeEmpty();
        places.ForEach(p => p.Dispose());
    }

    private sealed class Replying(Func<Task> meanwhile, LlmResponse reply) : ILlmProvider
    {
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }
        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            await meanwhile();
            return reply;
        }
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_working_run_keeps_its_worktree_from_another_areas_and_gives_it_back_at_its_end()
    {
        var (drake, tracker) = NewDrake();
        var task = TaskOfF1(tracker);
        string? kept = null;
        var model = new Replying(async () => kept = await AnotherAreasRunEndsAsync(),
            LlmResponse.Error("LLM error: 401 unauthorized", new LlmFailure(LlmFailureKind.Unauthorized, 401)));

        using (KoboldLairAgentFactory.UseProviders((_, _) => model))
            await drake.ExecuteTaskAsync(task, "coding").WaitAsync(TimeSpan.FromSeconds(60));

        kept.Should().Contain("another task");
        task.Status.Should().Be(TaskStatus.Failed);
        Directory.GetDirectories(Path.Combine(_repo, ".worktrees")).Should().BeEmpty("the run wrote nothing and has ended");
    }

    [Fact]
    public async Task A_planner_revising_in_the_worktree_holds_it_until_it_is_done()
    {
        var tracker = new TaskTracker();
        var planner = new KoboldPlannerAgent(new Replying(() => Task.CompletedTask, new LlmResponse()),
            new AgentOptions { WorkingDirectory = _repo });
        var drake = new Drake(_kobolds, tracker, Path.Combine(_repo, "tasks", "backend-tasks.md"), "ollama",
            specificationPath: Path.Combine(_repo, "specification.md"), projectId: "proj-wtm",
            projectRepository: _projects, gitService: _git, plannerAgent: planner);
        var task = TaskOfF1(tracker);

        var revising = await drake.PlannerForAsync(task.Id, null);
        (await AnotherAreasRunEndsAsync()).Should().Contain("another task");
        var (_, path) = await drake._worktrees.AcquireFeatureWorktreeAsync(task); // a run beside it
        revising.Dispose();
        revising.Dispose();

        (await AnotherAreasRunEndsAsync()).Should().Contain("another task", "the planner gave back its own use only");
        drake._worktrees.GiveBackWorktree(path);
        (await AnotherAreasRunEndsAsync()).Should().BeNull("the planner is done with it");
    }

    [Fact]
    public async Task A_clean_worktree_is_kept_while_its_commit_failed_or_its_task_waits_on_a_decision()
    {
        var (worktrees, tracker) = NewManager();
        var task = tracker.AddTask("[api-1] Build the store");
        task.FeatureId = "f1";
        var path = (await worktrees.SetupFeatureBranchWorktreeAsync(task)).WorktreePath!;

        task.Status = TaskStatus.Done;
        task.CommitFailed = true;
        worktrees.AcquireWorktree(path);
        (await worktrees.ReleaseWorktreeAsync(task, path)).Should().Contain("commit failed");

        task.CommitFailed = false;
        task.Status = TaskStatus.AwaitingHumanDecision;
        worktrees.AcquireWorktree(path);
        (await worktrees.ReleaseWorktreeAsync(task, path)).Should().Contain("decision");
        Directory.Exists(path).Should().BeTrue();

        task.Status = TaskStatus.Done;
        worktrees.AcquireWorktree(path);
        (await worktrees.ReleaseWorktreeAsync(task, path)).Should().BeNull("nothing holds it any more");
        Directory.Exists(path).Should().BeFalse();
        (await worktrees.ReleaseWorktreeAsync(task, null)).Should().BeNull("a run with no worktree has nothing to release");
    }
}
