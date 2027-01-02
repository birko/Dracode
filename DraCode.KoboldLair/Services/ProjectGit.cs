using System.Text.RegularExpressions;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Models.Git;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Result of a commit attempt. Tri-state so callers can tell "actually committed" from "nothing to commit" (suspicious
    /// when the agent claimed success) from a failure.
    /// </summary>
    public enum CommitResult
    {
        Committed,
        NoChanges,
        Failed
    }

    /// <summary>
    /// How DraCode uses Birko's <see cref="GitService"/> (TASK-132, Birko TASK-534/1049). Birko's calls throw on a failed
    /// git command; these give the answers DraCode's callers act on (created or not, the path or null, the commit's
    /// outcome), log the failure, and add KoboldLair's commit author and its view of a branch for the Git tab. The git
    /// commands run here are those Birko's service has no method for: the remote's default branch, and a project folder's own
    /// repository inside another one (TASK-376).
    /// </summary>
    public static class ProjectGit
    {
        /// <summary>Whether git can be run at all.</summary>
        public static async Task<bool> IsGitInstalledAsync(this GitService git, CancellationToken ct = default) =>
            await git.GetVersionAsync(ct) != null;

        /// <summary>Creates a repository on the default branch (nothing when one exists); false when git refused.</summary>
        public static Task<bool> InitRepositoryAsync(this GitService git, string path, ILogger? logger = null) =>
            TryAsync(() => git.InitAsync(path), logger, "initialize a repository in {Path}", path);

        /// <summary>
        /// Creates a repository in <paramref name="path"/> itself, also when the folder lies inside another repository
        /// (TASK-376), where <see cref="InitRepositoryAsync"/> finds the outer one and does nothing. Nothing when it has its own;
        /// false when git refused.
        /// </summary>
        public static async Task<bool> InitOwnRepositoryAsync(this GitService git, string path, ILogger? logger = null)
        {
            try
            {
                if (await HasOwnRepositoryAsync(path))
                    return true;
                var result = await RunGitAsync(path, ["init", "-b", git.DefaultBranch]);
                if (!result.Succeeded)
                    logger?.LogWarning("Could not initialize a repository in {Path}: {Error}", path, result.StandardError.Trim());
                return result.Succeeded;
            }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogWarning(ex, "Could not initialize a repository in {Path}", path);
                return false;
            }
        }

        /// <summary>Whether <paramref name="path"/> is a repository's own top folder, not merely a folder inside one.</summary>
        public static async Task<bool> HasOwnRepositoryAsync(string path) =>
            await PathInRepositoryAsync(path) is { Length: 0 };

        /// <summary>Whether <paramref name="path"/> is a folder of a repository that starts above it.</summary>
        public static async Task<bool> IsInsideAnotherRepositoryAsync(string path) =>
            await PathInRepositoryAsync(path) is { Length: > 0 };

        /// <summary>Whether the repository around <paramref name="path"/> tracks a file in it.</summary>
        public static async Task<bool> IsTrackedAsync(string path)
        {
            var result = await RunGitAsync(path, ["ls-files", "--", "."]);
            return result.Succeeded && result.StandardOutput.Trim().Length > 0;
        }

        /// <summary>
        /// The folder relative to the top of the repository git finds for it, empty at the top; null outside any repository.
        /// Git's own answer, so a short name, a link or the case of a path cannot make two spellings of one folder differ.
        /// </summary>
        private static async Task<string?> PathInRepositoryAsync(string path)
        {
            if (!Directory.Exists(path))
                return null;
            var result = await RunGitAsync(path, ["rev-parse", "--show-prefix"]);
            return result.Succeeded ? result.StandardOutput.Trim() : null;
        }

        private static Task<Birko.Helpers.ProcessRunResult> RunGitAsync(string path, IReadOnlyList<string> arguments, CancellationToken ct = default,
            TimeSpan? timeout = null) =>
            Birko.Helpers.ProcessRunner.RunAsync(new Birko.Helpers.ProcessRunRequest("git", arguments)
            {
                WorkingDirectory = path,
                Timeout = timeout ?? TimeSpan.FromSeconds(30)
            }, ct);

        /// <summary>Creates <paramref name="branch"/> at HEAD (nothing when it exists); false when git refused.</summary>
        public static Task<bool> TryCreateBranchAsync(this GitService git, string path, string branch, ILogger? logger = null) =>
            TryAsync(() => git.CreateBranchAsync(path, branch), logger, "create branch in {Path}", path);

        /// <summary>The worktree's path (an existing one reused), or null when git refused.</summary>
        public static async Task<string?> TryCreateWorktreeAsync(this GitService git, string path, string branch,
            string? worktreePath = null, ILogger? logger = null)
        {
            try
            {
                if (worktreePath == null)
                    IgnoreWorktrees(path);
                return await git.CreateWorktreeAsync(path, branch, worktreePath);
            }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogWarning(ex, "Could not create a worktree for {Branch} in {Path}", branch, path);
                return null;
            }
        }

        /// <summary>
        /// Has <c>.worktrees/</c> ignore itself, so a commit in the repository's own folder never takes the worktrees in
        /// (TASK-355). The repository, which may be a person's own, gets no ignore rule of KoboldLair's.
        /// </summary>
        private static void IgnoreWorktrees(string repository)
        {
            var ignore = Path.Combine(repository, ".worktrees", ".gitignore");
            if (File.Exists(ignore))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(ignore)!);
            File.WriteAllText(ignore, "*\n");
        }

        /// <summary>
        /// Removes a worktree, uncommitted work in it included (Birko removes with --force): a caller keeps a worktree
        /// that holds work by checking <see cref="HasUncommittedChangesAsync"/> first. False when git refused.
        /// </summary>
        public static Task<bool> TryRemoveWorktreeAsync(this GitService git, string path, string worktreePath, ILogger? logger = null) =>
            TryAsync(() => git.RemoveWorktreeAsync(path, worktreePath), logger, "remove a worktree of {Path}", path);

        /// <summary>Forgets worktrees whose folder is gone; false when <paramref name="path"/> is not a repository or git refused.</summary>
        public static Task<bool> TryPruneWorktreesAsync(this GitService git, string path, ILogger? logger = null) =>
            TryAsync(() => git.PruneWorktreesAsync(path), logger, "prune worktrees of {Path}", path);

        /// <summary>Deletes a branch; false when git refused (an unmerged branch without <paramref name="force"/>).</summary>
        public static Task<bool> TryDeleteBranchAsync(this GitService git, string path, string branch, bool force = false, ILogger? logger = null) =>
            TryAsync(() => git.DeleteBranchAsync(path, branch, force), logger, "delete a branch in {Path}", path);

        /// <summary>
        /// Deletes a branch just merged into <paramref name="baseBranch"/> (TASK-405). Git's own check compares with the branch
        /// checked out, so on another one it refused; the base is asked instead, and a branch that gained a commit since stays.
        /// </summary>
        public static async Task<bool> TryDeleteMergedBranchAsync(this GitService git, string path, string branch, string baseBranch,
            ILogger? logger = null)
        {
            bool merged;
            try { merged = !(await git.GetUnmergedBranchesAsync(path, baseBranch)).Contains(branch, StringComparer.Ordinal); }
            catch (Exception ex) when (IsGitFailure(ex)) { merged = false; }
            return await git.TryDeleteBranchAsync(path, branch, force: merged, logger);
        }

        /// <summary>
        /// Whether a working tree holds changes no commit has: modified, staged or untracked files (TASK-168). False for a
        /// folder that is gone; null when git cannot tell, which a caller deciding whether to delete the tree treats as "yes".
        /// </summary>
        public static async Task<bool?> HasUncommittedChangesAsync(this GitService git, string workingTree)
        {
            if (!Directory.Exists(workingTree))
                return false;
            try { return (await git.GetStatusAsync(workingTree)).Count > 0; }
            catch (Exception ex) when (IsGitFailure(ex)) { return null; }
        }

        /// <summary>Commits what is staged, as <paramref name="authorName"/> (KoboldLair's own address for it).</summary>
        public static async Task<CommitResult> CommitChangesAsync(this GitService git, string path, string message,
            string? authorName = null, ILogger? logger = null)
        {
            try
            {
                var (name, email) = Author(authorName);
                return await git.CommitAsync(path, message, name, email) == CommitOutcome.Committed
                    ? CommitResult.Committed
                    : CommitResult.NoChanges;
            }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogError(ex, "Could not commit in {Path}", path);
                return CommitResult.Failed;
            }
        }

        /// <summary>
        /// Stages exactly <paramref name="files"/> and commits them (the lifecycle layer's own files, TASK-213). Anything else
        /// already staged, by a person or by a task whose commit failed, stays staged and out of the commit (TASK-405).
        /// </summary>
        public static async Task<CommitResult> CommitFilesAsync(this GitService git, string path, string message,
            IReadOnlyList<string> files, string? authorName = null, ILogger? logger = null)
        {
            if (files.Count == 0)
                return CommitResult.NoChanges;
            try { await git.StageAsync(path, files); }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogError(ex, "Could not stage files in {Path}", path);
                return CommitResult.Failed;
            }
            try
            {
                // Birko's commit takes all that is staged, under its lock on the repository; git commits named files itself, so
                // that is done here only when there is something to leave out
                var others = await RunGitAsync(path, ["diff", "--cached", "--quiet", "--", ":(top)", .. files.Select(f => ":(exclude,literal)" + f)]);
                if (!others.Succeeded)
                    return await CommitOnlyAsync(path, message, files, authorName, logger);
            }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogError(ex, "Could not commit in {Path}", path);
                return CommitResult.Failed;
            }
            return await git.CommitChangesAsync(path, message, authorName ?? "KoboldLair", logger);
        }

        private static async Task<CommitResult> CommitOnlyAsync(string path, string message, IReadOnlyList<string> files,
            string? authorName, ILogger? logger)
        {
            if ((await RunGitAsync(path, ["--literal-pathspecs", "diff", "--cached", "--quiet", "--", .. files])).Succeeded)
                return CommitResult.NoChanges;
            var (committer, committerEmail) = Author(null);
            var (author, authorEmail) = Author(authorName);
            var commit = await RunGitAsync(path, ["-c", $"user.name={committer}", "-c", $"user.email={committerEmail}", "--literal-pathspecs",
                "commit", "-m", message, $"--author={author} <{authorEmail}>", "--only", "--", .. files], timeout: TimeSpan.FromMinutes(2));
            if (commit.Succeeded)
                return CommitResult.Committed;
            logger?.LogError("Could not commit in {Path}: {Error}", path, commit.StandardError.Trim());
            return CommitResult.Failed;
        }

        /// <summary>A feature's branch: <c>feature/{first 8 of its id}-{its name, sanitized}</c> (Birko's sanitizing rule).</summary>
        public static string CreateFeatureBranchName(string featureId, string featureName) =>
            $"feature/{(featureId.Length > 8 ? featureId[..8] : featureId)}-{GitService.SanitizeBranchName(featureName)}";

        /// <summary>
        /// The server's git options: commits and merges have KoboldLair as committer whatever git configuration the
        /// machine or repository holds (TASK-270, Birko TASK-1091; the person's choice), so a server user with none
        /// commits. A commit's author stays the Kobold named for it.
        /// </summary>
        public static GitServiceOptions ServerOptions()
        {
            var (name, email) = Author(null);
            return new GitServiceOptions
            {
                DefaultBranch = "main",
                MergeWithLocalChanges = true,
                CommitterName = name,
                CommitterEmail = email
            };
        }

        /// <summary>KoboldLair's author for a name: the name, and an address made from it under koboldlair.local.</summary>
        public static (string Name, string Email) Author(string? name)
        {
            var author = string.IsNullOrWhiteSpace(name) ? "KoboldLair" : name;
            return (author, Regex.Replace(author.ToLowerInvariant(), "[^a-z0-9-]", "-") + "@koboldlair.local");
        }

        /// <summary>
        /// The branch a repository's work is merged into (TASK-372): the remote's default branch when it is here too, else the
        /// first of <c>main</c>, <c>master</c>, <c>develop</c> and <c>trunk</c> it has, else the one checked out, unless that is
        /// a feature's. A repository none of these settles, a new one included, gets KoboldLair's own <c>main</c>.
        /// </summary>
        public static async Task<string> GetBaseBranchAsync(this GitService git, string path, CancellationToken ct = default)
        {
            try
            {
                if (await RemoteDefaultBranchAsync(path, ct) is { } remote && await git.BranchExistsAsync(path, remote, ct))
                    return remote;
                foreach (var name in new[] { git.DefaultBranch, "master", "develop", "trunk" })
                    if (await git.BranchExistsAsync(path, name, ct))
                        return name;
                if (await git.GetCurrentBranchAsync(path, ct) is { } current && !current.StartsWith("feature/", StringComparison.Ordinal))
                    return current;
            }
            catch (Exception ex) when (IsGitFailure(ex)) { }
            return git.DefaultBranch;
        }

        /// <summary>What <c>origin</c> called its default branch when it was cloned; null with no such remote.</summary>
        private static async Task<string?> RemoteDefaultBranchAsync(string path, CancellationToken ct)
        {
            const string prefix = "refs/remotes/origin/";
            var result = await RunGitAsync(path, ["symbolic-ref", "--quiet", prefix + "HEAD"], ct);
            var name = result.StandardOutput.Trim();
            return result.Succeeded && name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : null;
        }

        private static readonly Regex FeatureBranch = new("^feature/([^-]+)-(.+)$", RegexOptions.Compiled);

        /// <summary>
        /// The Git tab's branch list (TASK-156): Birko's summaries, each with whether it merges cleanly into the base
        /// (computed read-only) and the feature its name belongs to (<c>feature/{id}-{name}</c>). Empty outside a repository,
        /// and in one without the base.
        /// </summary>
        public static async Task<List<BranchSummary>> ListBranchReviewsAsync(this GitService git, string path, string baseBranch)
        {
            var branches = new List<BranchSummary>();
            if (!await git.HasBranchAsync(path, baseBranch))
                return branches; // nothing to compare with: only a feature's branch is here, say
            foreach (var branch in await git.ListBranchesAsync(path, baseBranch))
            {
                var (clean, conflicts) = await git.TryCheckMergeAsync(path, branch.Name, baseBranch);
                var feature = FeatureBranch.Match(branch.Name);
                branches.Add(new BranchSummary
                {
                    Name = branch.Name,
                    Ahead = branch.Ahead,
                    Behind = branch.Behind,
                    LastCommitHash = branch.LastCommitSha.Length > 7 ? branch.LastCommitSha[..7] : branch.LastCommitSha,
                    LastCommitDate = branch.LastCommitDate.UtcDateTime,
                    LastCommitMessage = branch.LastCommitSubject,
                    MergesCleanly = clean,
                    Conflicts = conflicts,
                    FeatureId = feature.Success ? feature.Groups[1].Value : null,
                    FeatureName = feature.Success ? feature.Groups[2].Value.Replace("-", " ") : null,
                });
            }
            return branches;
        }

        /// <summary>Whether a branch merges cleanly and its conflicting files; null when git cannot tell (git before 2.38).</summary>
        public static async Task<(bool? Clean, List<string> Conflicts)> TryCheckMergeAsync(this GitService git, string path,
            string branch, string baseBranch)
        {
            try
            {
                var check = await git.CheckMergeAsync(path, branch, baseBranch);
                return (check.CanMerge, check.Conflicts.ToList());
            }
            catch (Exception ex) when (IsGitFailure(ex)) { return (null, new List<string>()); }
        }

        /// <summary>
        /// A branch's changes against the base, file by file, for the Git tab (TASK-156): Birko's per-file diff in the
        /// shape the web client reads. Null for a branch the repository does not have, or a name git would refuse.
        /// </summary>
        public static async Task<BranchDiff?> GetBranchReviewAsync(this GitService git, string path, string branch, string baseBranch)
        {
            GitBranchFiles? files;
            try { files = await git.GetBranchFilesAsync(path, branch, baseBranch); }
            catch (ArgumentException) { return null; } // not a usable branch name: never passed to git
            if (files == null)
                return null;
            return new BranchDiff
            {
                Branch = files.Branch,
                Base = files.Base,
                Truncated = files.Truncated,
                Files = files.Files.Select(f => new BranchFileChange
                {
                    Path = f.Path,
                    OldPath = f.OldPath,
                    Status = f.Status switch
                    {
                        GitFileChangeStatus.Added => "Added",
                        GitFileChangeStatus.Modified => "Modified",
                        GitFileChangeStatus.Deleted => "Deleted",
                        GitFileChangeStatus.Renamed => "Renamed",
                        GitFileChangeStatus.Copied => "Copied",
                        _ => "Changed",
                    },
                    Added = f.Added,
                    Deleted = f.Deleted,
                    Binary = f.Binary,
                    Patch = f.Patch,
                    Truncated = f.Truncated,
                }).ToList(),
            };
        }

        /// <summary>Whether a local branch exists; false for a name git would refuse (an option-like or invalid name).</summary>
        public static async Task<bool> HasBranchAsync(this GitService git, string path, string branch)
        {
            try { return await git.BranchExistsAsync(path, branch); }
            catch (ArgumentException) { return false; }
        }

        private static bool IsGitFailure(Exception ex) =>
            ex is GitCommandException or InvalidOperationException or IOException or ArgumentException
                or System.ComponentModel.Win32Exception or TimeoutException;

        private static async Task<bool> TryAsync(Func<Task> operation, ILogger? logger, string what, string path)
        {
            try
            {
                await operation();
                return true;
            }
            catch (Exception ex) when (IsGitFailure(ex))
            {
                logger?.LogWarning(ex, "Could not " + what, path);
                return false;
            }
        }
    }
}
