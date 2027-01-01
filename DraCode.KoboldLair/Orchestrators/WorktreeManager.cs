using Birko.VersionControl.Git;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Orchestrators
{
    /// <summary>
    /// A Drake's feature worktrees (TASK-341, CR-42): which branch a task's feature has, the worktree its runs work in,
    /// how many runs use each, and whether a run's end removes it (TASK-168's rules). Also where the project's repository
    /// lives. Built over its Drake, whose git service, project and Wyvern it reads.
    /// </summary>
    internal sealed class WorktreeManager
    {
        private readonly Drake _drake;

        internal WorktreeManager(Drake drake) => _drake = drake;

        /// <summary>
        /// The git branch of the feature a task belongs to (its <see cref="TaskRecord.FeatureId"/>), or null
        /// </summary>
        public static string? ResolveFeatureBranch(TaskRecord task, IEnumerable<Feature> features)
        {
            if (string.IsNullOrEmpty(task.FeatureId))
                return null;
            var branch = features.FirstOrDefault(f => string.Equals(f.Id, task.FeatureId, StringComparison.Ordinal))?.GitBranch;
            return string.IsNullOrWhiteSpace(branch) ? null : branch;
        }

        /// <summary>
        /// Whether this project can hold a task's commit (TASK-286, CR-10): a git service, git installed and the project
        /// folder a repository. When that cannot be told, true, so a replay keeps its cautious demotion.
        /// </summary>
        internal async Task<bool> ProjectHasRepositoryAsync()
        {
            if (_drake._gitService == null)
                return false;
            try
            {
                var folder = GetProjectFolder();
                return !string.IsNullOrEmpty(folder) && await _drake._gitService.IsGitInstalledAsync()
                    && await _drake._gitService.IsRepositoryAsync(folder);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogDebug(ex, "Could not tell whether the project holds a repository");
                return true;
            }
        }

        /// <summary>
        /// The task's feature worktree, counted as used from here on (TASK-395): a run ending meanwhile cannot remove it. Give it
        /// back with <see cref="ReleaseWorktreeAsync"/> after a run, or <see cref="GiveBackWorktree"/> when none took place.
        /// </summary>
        internal async Task<(string? BranchName, string? WorktreePath)> AcquireFeatureWorktreeAsync(TaskRecord task)
        {
            var gate = GateOf(GetProjectFolder());
            await gate.WaitAsync();
            try
            {
                var worktree = await SetupFeatureBranchWorktreeAsync(task);
                if (worktree.WorktreePath != null)
                    AcquireWorktree(worktree.WorktreePath);
                return worktree;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Sets up a git worktree for the task's feature branch, enabling parallel work across branches. It is not counted as
        /// used; anything working in it takes it with <see cref="AcquireFeatureWorktreeAsync"/>.
        /// Returns (branchName, worktreePath) if a worktree was created, (null, null) otherwise.
        /// </summary>
        internal async Task<(string? BranchName, string? WorktreePath)> SetupFeatureBranchWorktreeAsync(TaskRecord task)
        {
            if (_drake._gitService == null)
                return (null, null);

            try
            {
                var projectFolder = GetProjectFolder();
                if (projectFolder == null) return (null, null);

                if (!await _drake._gitService.IsGitInstalledAsync() || !await _drake._gitService.IsRepositoryAsync(projectFolder))
                    return (null, null);

                // Find the feature branch for this task
                string? featureBranch = null;

                // First try: the task's own FeatureId against the features sidecar (no Wyvern instance needed)
                if (!string.IsNullOrEmpty(task.FeatureId))
                {
                    var specification = await _drake.LoadSpecificationAsync();
                    featureBranch = ResolveFeatureBranch(task, specification?.Features ?? new List<Feature>())
                        ?? _drake._wyvern?.GetFeatureBranch(task.FeatureId);
                }

                // Second try: find via Wyvern analysis task-to-feature mapping
                if (featureBranch == null && _drake._wyvern?.Analysis != null)
                {
                    foreach (var area in _drake._wyvern.Analysis.Areas)
                    {
                        var wyvernTask = area.Tasks.FirstOrDefault(t =>
                            task.Task.Contains(t.Description, StringComparison.OrdinalIgnoreCase) ||
                            t.Description.Contains(task.Task.Split('(')[0].Trim(), StringComparison.OrdinalIgnoreCase));

                        if (wyvernTask?.FeatureId != null)
                        {
                            featureBranch = _drake._wyvern.GetFeatureBranch(wyvernTask.FeatureId);
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(featureBranch))
                    return (null, null);

                // Create a worktree for this feature branch (reuses existing if available)
                var worktreePath = await _drake._gitService.TryCreateWorktreeAsync(projectFolder, featureBranch, logger: _drake._logger);
                if (worktreePath != null)
                {
                    _drake._logger?.LogInformation("Worktree ready at {Path} for branch {Branch} (task {TaskId})",
                        worktreePath, featureBranch, task.Id[..Math.Min(8, task.Id.Length)]);
                    return (featureBranch, worktreePath);
                }

                _drake._logger?.LogWarning("Failed to create worktree for branch {Branch} (task {TaskId})",
                    featureBranch, task.Id[..Math.Min(8, task.Id.Length)]);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Error setting up worktree for task {TaskId}", task.Id);
            }

            return (null, null);
        }

        /// <summary>The folder of the project's code in its feature worktree; <see cref="ProjectWorkspace.InWorktree"/>.</summary>
        internal string CodeFolder(string worktreePath) => ProjectWorkspace.InWorktree(Project, worktreePath);

        /// <summary>
        /// Where a task's checks read its work when no Kobold says (orphan recovery): its worktree's code folder when there
        /// is one, else the project's.
        /// </summary>
        internal string? CodeFolderOrProjects(string? worktreePath) =>
            worktreePath != null && CodeFolder(worktreePath) is var folder && Directory.Exists(folder)
                ? folder
                : _drake.ResolveWorkspacePath();

        private Project? Project =>
            string.IsNullOrEmpty(_drake._projectId) ? null : _drake._projectRepository?.GetById(_drake._projectId);

        /// <summary>
        /// Runs using each feature worktree right now (TASK-168): a worktree is shared by its feature's tasks. One count for
        /// the process (TASK-395), since the feature's tasks may be in several areas, each with its own Drake.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _worktreeUsers =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>One per repository: setting a worktree up and taking it, or checking and removing it, is one step (TASK-395).</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates =
            new(StringComparer.OrdinalIgnoreCase);

        private static SemaphoreSlim GateOf(string? projectFolder) =>
            _gates.GetOrAdd(string.IsNullOrEmpty(projectFolder) ? "" : Path.GetFullPath(projectFolder), _ => new SemaphoreSlim(1, 1));

        /// <summary>A run starts using <paramref name="worktreePath"/>.</summary>
        internal void AcquireWorktree(string worktreePath) =>
            _worktreeUsers.AddOrUpdate(Path.GetFullPath(worktreePath), 1, (_, n) => n + 1);

        /// <summary>
        /// Stops counting a use and leaves the worktree where it is: the run it was taken for did not start and will be tried
        /// again, or it was only read. Returns how many uses are left.
        /// </summary>
        internal int GiveBackWorktree(string? worktreePath)
        {
            if (worktreePath == null)
                return 0;
            var key = Path.GetFullPath(worktreePath);
            var others = _worktreeUsers.AddOrUpdate(key, 0, (_, n) => Math.Max(0, n - 1));
            if (others == 0)
                _worktreeUsers.TryRemove(new KeyValuePair<string, int>(key, 0));
            return others;
        }

        /// <summary>
        /// A run is done with its feature worktree (TASK-168). The worktree is removed only when nothing would be lost:
        /// it is kept while its commit failed (manual recovery), while its task waits on a decision, while another run of
        /// the feature still uses it, and while it holds uncommitted work — a run cancelled by a shutdown, a failed run,
        /// or any run that ended without committing, so a resumed run continues on its files. A worktree kept that way
        /// is reused by the feature's next run (<see cref="GitService.CreateWorktreeAsync"/>) and removed after the run
        /// that commits and leaves it clean. Returns why it was kept, or null when it was removed.
        /// </summary>
        internal async Task<string?> ReleaseWorktreeAsync(TaskRecord task, string? worktreePath)
        {
            if (worktreePath == null)
                return null;

            var gate = GateOf(GetProjectFolder());
            await gate.WaitAsync();
            try
            {
                return await ReleaseWorktreeLockedAsync(task, worktreePath);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>For tests: runs once a release has decided to remove its worktree, before it does.</summary>
        internal Func<Task>? BeforeRemoval { get; set; }

        private async Task<string?> ReleaseWorktreeLockedAsync(TaskRecord task, string worktreePath)
        {
            var others = GiveBackWorktree(worktreePath);

            string? keep = null;
            if (task.CommitFailed)
                keep = "its commit failed — manual recovery required";
            else if (TaskLifecycle.IsParked(task.Status))
                keep = "its task waits on a decision";
            else if (others > 0)
                keep = "another task of this feature is still running in it";
            else if (_drake._gitService != null && await _drake._gitService.HasUncommittedChangesAsync(worktreePath) != false)
                keep = "it holds work no commit has (the run ended without committing)";

            if (keep != null)
            {
                _drake._logger?.LogInformation("Keeping worktree {Path} after task {TaskId}: {Reason}",
                    worktreePath, task.Id[..Math.Min(8, task.Id.Length)], keep);
                return keep;
            }

            if (BeforeRemoval != null)
                await BeforeRemoval();
            await CleanupWorktreeAsync(worktreePath);
            return null;
        }

        /// <summary>
        /// Removes a git worktree after task execution (<see cref="ReleaseWorktreeAsync"/> decides whether).
        /// </summary>
        private async Task CleanupWorktreeAsync(string worktreePath)
        {
            if (_drake._gitService == null) return;

            try
            {
                var projectFolder = GetProjectFolder();
                if (projectFolder == null) return;

                await _drake._gitService.TryRemoveWorktreeAsync(projectFolder, worktreePath, _drake._logger);
                _drake._logger?.LogDebug("Cleaned up worktree at {Path}", worktreePath);
            }
            catch (Exception ex)
            {
                _drake._logger?.LogWarning(ex, "Failed to cleanup worktree at {Path}", worktreePath);
            }
        }

        /// <summary>
        /// Gets the folder where the git repository lives.
        /// For external projects: returns the SourcePath (where the real .git is)
        /// For new projects: returns the KoboldLair project folder (parent of tasks/)
        /// </summary>
        internal string? GetProjectFolder()
        {
            // For external projects, git operations target the external source directory
            if (Project is { } project && ProjectWorkspace.ImportedSource(project) is { } source)
                return source;

            // For new projects: go up from tasks/ to the project root
            var tasksDir = Path.GetDirectoryName(_drake._outputMarkdownPath);
            if (string.IsNullOrEmpty(tasksDir)) return null;

            var projectRoot = Path.GetDirectoryName(tasksDir);
            return !string.IsNullOrEmpty(projectRoot) && Directory.Exists(projectRoot) ? projectRoot : tasksDir;
        }
    }
}
