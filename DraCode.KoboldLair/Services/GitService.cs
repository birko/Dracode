using System.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DraCode.KoboldLair.Models.Git;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Result of a commit attempt. Tri-state so callers can distinguish "actually committed"
    /// from "nothing to commit" (which is suspicious when the agent claimed success).
    /// </summary>
    public enum CommitResult
    {
        /// <summary>A new commit was created.</summary>
        Committed,
        /// <summary>Working tree was clean — no commit was made. Suspicious if the caller expected changes.</summary>
        NoChanges,
        /// <summary>git commit failed (non-zero exit, error output, or exception).</summary>
        Failed
    }

    /// <summary>
    /// Service for git operations on project repositories
    /// </summary>
    public class GitService
    {
        private readonly ILogger<GitService> _logger;
        private bool? _gitInstalled;

        /// <summary>
        /// Per-project mutex to prevent concurrent git operations on the same repository.
        /// Keyed by normalized absolute path of the git working directory.
        /// </summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _repoLocks = new();

        public GitService(ILogger<GitService> logger)
        {
            _logger = logger;
        }

        private static SemaphoreSlim GetRepoLock(string workingDirectory)
        {
            var key = Path.GetFullPath(workingDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return _repoLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        }

        /// <summary>
        /// Checks if git is installed and available on the system
        /// </summary>
        public async Task<bool> IsGitInstalledAsync()
        {
            if (_gitInstalled.HasValue)
                return _gitInstalled.Value;

            try
            {
                var result = await RunGitCommandAsync(".", "--version");
                _gitInstalled = result.Success;
                if (_gitInstalled.Value)
                {
                    _logger.LogInformation("Git detected: {Version}", result.Output.Trim());
                }
                return _gitInstalled.Value;
            }
            catch
            {
                _gitInstalled = false;
                return false;
            }
        }

        /// <summary>
        /// Checks if a directory is a git repository
        /// </summary>
        public async Task<bool> IsRepositoryAsync(string projectFolder)
        {
            var gitDir = Path.Combine(projectFolder, ".git");
            if (Directory.Exists(gitDir))
                return true;

            var result = await RunGitCommandAsync(projectFolder, "rev-parse", "--git-dir");
            return result.Success;
        }

        /// <summary>
        /// Initializes a new git repository in the project folder
        /// </summary>
        public async Task<bool> InitRepositoryAsync(string projectFolder)
        {
            if (!await IsGitInstalledAsync())
            {
                _logger.LogWarning("Cannot init repository - git is not installed");
                return false;
            }

            if (await IsRepositoryAsync(projectFolder))
            {
                _logger.LogDebug("Repository already exists at {Path}", projectFolder);
                return true;
            }

            var result = await RunGitCommandAsync(projectFolder, "init", "-b", "main");
            if (result.Success)
            {
                _logger.LogInformation("Initialized git repository at {Path}", projectFolder);

                // Configure user for this repo if not set globally
                await RunGitCommandAsync(projectFolder, "config", "user.email", "koboldlair@local");
                await RunGitCommandAsync(projectFolder, "config", "user.name", "KoboldLair");
            }
            else
            {
                _logger.LogError("Failed to init repository: {Error}", result.Error);
            }

            return result.Success;
        }

        /// <summary>
        /// Creates a new branch from the current HEAD
        /// </summary>
        public async Task<bool> CreateBranchAsync(string projectFolder, string branchName)
        {
            if (!await IsRepositoryAsync(projectFolder))
            {
                _logger.LogWarning("Cannot create branch - not a git repository: {Path}", projectFolder);
                return false;
            }

            // Check if branch already exists
            var checkResult = await RunGitCommandAsync(projectFolder, "branch", "--list", branchName);
            if (!string.IsNullOrWhiteSpace(checkResult.Output))
            {
                _logger.LogDebug("Branch {Branch} already exists", branchName);
                return true;
            }

            var result = await RunGitCommandAsync(projectFolder, "branch", branchName);
            if (result.Success)
            {
                _logger.LogInformation("Created branch {Branch} in {Path}", branchName, projectFolder);
            }
            else
            {
                _logger.LogError("Failed to create branch {Branch}: {Error}", branchName, result.Error);
            }

            return result.Success;
        }

        /// <summary>
        /// Checks out a branch
        /// </summary>
        public async Task<bool> CheckoutBranchAsync(string projectFolder, string branchName)
        {
            if (!await IsRepositoryAsync(projectFolder))
                return false;

            var result = await RunGitCommandAsync(projectFolder, "checkout", branchName);
            if (result.Success)
            {
                _logger.LogDebug("Checked out branch {Branch}", branchName);
            }
            else
            {
                _logger.LogError("Failed to checkout branch {Branch}: {Error}", branchName, result.Error);
            }

            return result.Success;
        }

        /// <summary>
        /// Gets the current branch name
        /// </summary>
        public async Task<string?> GetCurrentBranchAsync(string projectFolder)
        {
            var result = await RunGitCommandAsync(projectFolder, "branch", "--show-current");
            return result.Success ? result.Output.Trim() : null;
        }

        /// <summary>
        /// Stages all changes in the repository
        /// </summary>
        public async Task<bool> StageAllAsync(string projectFolder)
        {
            var result = await RunGitCommandAsync(projectFolder, "add", "-A");
            return result.Success;
        }

        /// <summary>
        /// Stages specific files
        /// </summary>
        /// <summary>
        /// Commits exactly <paramref name="files"/> (added, changed or removed), whatever else is staged in the repository
        /// (TASK-213: KoboldLair's lifecycle files, never a person's own work in progress).
        /// </summary>
        public async Task<CommitResult> CommitFilesAsync(string projectFolder, string message, IReadOnlyList<string> files,
            string? authorName = null)
        {
            if (files.Count == 0)
                return CommitResult.NoChanges;
            var add = new List<string> { "add", "-A", "--" };
            add.AddRange(files);
            if (!(await RunGitCommandAsync(projectFolder, add.ToArray())).Success)
                return CommitResult.Failed;
            var author = authorName ?? "KoboldLair";
            var email = System.Text.RegularExpressions.Regex.Replace(author.ToLowerInvariant(), @"[^a-z0-9\-]", "-");
            var commit = new List<string> { "commit", "-m", message, $"--author={author} <{email}@koboldlair.local>", "--" };
            commit.AddRange(files);
            var result = await RunGitCommandAsync(projectFolder, commit.ToArray());
            if (result.Success)
                return CommitResult.Committed;
            _logger.LogWarning("Could not commit {Count} lifecycle file(s) in {Path}: {Error}", files.Count, projectFolder, result.Error);
            return CommitResult.Failed;
        }

        public async Task<bool> StageFilesAsync(string projectFolder, params string[] files)
        {
            var args = new List<string> { "add" };
            args.AddRange(files);
            var result = await RunGitCommandAsync(projectFolder, args.ToArray());
            return result.Success;
        }

        /// <summary>
        /// Creates a commit with the given message
        /// </summary>
        /// <param name="projectFolder">Repository path</param>
        /// <param name="message">Commit message</param>
        /// <param name="authorName">Optional author name (defaults to KoboldLair)</param>
        public async Task<CommitResult> CommitChangesAsync(string projectFolder, string message, string? authorName = null)
        {
            // Check if there are changes to commit
            var statusResult = await RunGitCommandAsync(projectFolder, "status", "--porcelain");
            if (string.IsNullOrWhiteSpace(statusResult.Output))
            {
                _logger.LogDebug("No changes to commit in {Path}", projectFolder);
                return CommitResult.NoChanges;
            }

            var author = authorName ?? "KoboldLair";
            var sanitizedEmail = System.Text.RegularExpressions.Regex.Replace(
                author.ToLowerInvariant(), @"[^a-z0-9\-]", "-");
            var result = await RunGitCommandAsync(projectFolder, "commit", "-m", message, $"--author={author} <{sanitizedEmail}@koboldlair.local>");

            if (result.Success)
            {
                _logger.LogInformation("Created commit in {Path}: {Message}", projectFolder, message.Split('\n')[0]);
                return CommitResult.Committed;
            }

            _logger.LogError("Failed to commit: {Error}", result.Error);
            return CommitResult.Failed;
        }

        /// <summary>
        /// Gets the SHA of the last commit on the current branch
        /// </summary>
        public async Task<string?> GetLastCommitShaAsync(string projectFolder)
        {
            var result = await RunGitCommandAsync(projectFolder, "rev-parse", "HEAD");
            return result.Success ? result.Output.Trim() : null;
        }

        /// <summary>
        /// Gets the list of files that were added or modified in a specific commit
        /// </summary>
        public async Task<List<string>> GetFilesFromCommitAsync(string projectFolder, string commitSha)
        {
            var files = new List<string>();
            
            if (!await IsRepositoryAsync(projectFolder))
                return files;

            // Use diff-tree to get files from commit
            // --no-commit-id: suppress commit ID output
            // --name-only: show only file names
            // -r: recurse into subdirectories
            var result = await RunGitCommandAsync(projectFolder, "diff-tree", "--no-commit-id", "--name-only", "-r", commitSha);
            
            if (result.Success && !string.IsNullOrWhiteSpace(result.Output))
            {
                files = result.Output
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(f => f.Trim())
                    .Where(f => !string.IsNullOrEmpty(f))
                    .ToList();
            }

            return files;
        }

        /// <summary>
        /// Gets all branches that are not merged into main
        /// </summary>
        public async Task<List<GitBranch>> GetUnmergedBranchesAsync(string projectFolder)
        {
            var branches = new List<GitBranch>();

            if (!await IsRepositoryAsync(projectFolder))
                return branches;

            // Get unmerged branches
            var result = await RunGitCommandAsync(projectFolder, "branch", "--no-merged", "main");
            if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
                return branches;

            var branchNames = result.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(b => b.Trim().TrimStart('*').Trim())
                .Where(b => !string.IsNullOrEmpty(b) && b != "main");

            foreach (var branchName in branchNames)
            {
                var branch = await GetBranchInfoAsync(projectFolder, branchName);
                if (branch != null)
                {
                    branches.Add(branch);
                }
            }

            return branches;
        }

        /// <summary>
        /// Gets detailed information about a branch
        /// </summary>
        public async Task<GitBranch?> GetBranchInfoAsync(string projectFolder, string branchName)
        {
            var branch = new GitBranch { Name = branchName };

            // Get last commit info
            var logResult = await RunGitCommandAsync(projectFolder, "log", "-1", "--format=%h|%s|%ci", branchName);
            if (logResult.Success && !string.IsNullOrWhiteSpace(logResult.Output))
            {
                var parts = logResult.Output.Trim().Split('|');
                if (parts.Length >= 3)
                {
                    branch.LastCommitHash = parts[0];
                    branch.LastCommitMessage = parts[1];
                    if (DateTime.TryParse(parts[2], out var date))
                    {
                        branch.LastCommitDate = date;
                    }
                }
            }

            // Get commits ahead of main
            var aheadResult = await RunGitCommandAsync(projectFolder, "rev-list", "--count", $"main..{branchName}");
            if (aheadResult.Success && int.TryParse(aheadResult.Output.Trim(), out var ahead))
            {
                branch.CommitsAheadOfMain = ahead;
            }

            // Check for conflicts with main (dry-run merge)
            var mergeCheck = await CanMergeBranchAsync(projectFolder, branchName);
            branch.HasConflictsWithMain = !mergeCheck.CanMerge;

            // Extract feature info from branch name (feature/{id}-{name})
            var match = Regex.Match(branchName, @"^feature/([^-]+)-(.+)$");
            if (match.Success)
            {
                branch.FeatureId = match.Groups[1].Value;
                branch.FeatureName = match.Groups[2].Value.Replace("-", " ");
            }

            return branch;
        }

        /// <summary>
        /// Checks if a branch can be merged into the target branch without conflicts
        /// </summary>
        public async Task<MergeCheckResult> CanMergeBranchAsync(string projectFolder, string sourceBranch, string targetBranch = "main")
        {
            var result = new MergeCheckResult();

            if (!await IsRepositoryAsync(projectFolder))
            {
                result.ErrorMessage = "Not a git repository";
                return result;
            }

            // Save current branch
            var currentBranch = await GetCurrentBranchAsync(projectFolder);

            try
            {
                // Checkout target branch
                await CheckoutBranchAsync(projectFolder, targetBranch);

                // Try merge with --no-commit --no-ff to test
                var mergeResult = await RunGitCommandAsync(projectFolder, "merge", "--no-commit", "--no-ff", sourceBranch);

                if (mergeResult.Success)
                {
                    result.CanMerge = true;

                    // Check if it could be fast-forward
                    var ffResult = await RunGitCommandAsync(projectFolder, "merge-base", "--is-ancestor", targetBranch, sourceBranch);
                    result.CanFastForward = ffResult.Success;

                    // Get commit count
                    var countResult = await RunGitCommandAsync(projectFolder, "rev-list", "--count", $"{targetBranch}..{sourceBranch}");
                    if (int.TryParse(countResult.Output.Trim(), out var count))
                    {
                        result.CommitsToMerge = count;
                    }
                }
                else
                {
                    result.CanMerge = false;

                    // Get conflict files
                    var conflictResult = await RunGitCommandAsync(projectFolder, "diff", "--name-only", "--diff-filter=U");
                    if (!string.IsNullOrWhiteSpace(conflictResult.Output))
                    {
                        result.PotentialConflicts = conflictResult.Output
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .ToList();
                    }
                }

                // Abort the test merge
                await RunGitCommandAsync(projectFolder, "merge", "--abort");
            }
            catch (Exception ex)
            {
                result.ErrorMessage = ex.Message;
                // Try to abort any in-progress merge
                await RunGitCommandAsync(projectFolder, "merge", "--abort");
            }
            finally
            {
                // Restore original branch
                if (!string.IsNullOrEmpty(currentBranch))
                {
                    await CheckoutBranchAsync(projectFolder, currentBranch);
                }
            }

            return result;
        }

        /// <summary>
        /// Merges a source branch into the target branch using merge commit strategy
        /// </summary>
        public async Task<MergeResult> MergeBranchAsync(string projectFolder, string sourceBranch, string targetBranch = "main")
        {
            if (!await IsRepositoryAsync(projectFolder))
            {
                return MergeResult.Failed("Not a git repository");
            }

            // First check if merge is possible
            var canMerge = await CanMergeBranchAsync(projectFolder, sourceBranch, targetBranch);
            if (!canMerge.CanMerge)
            {
                return MergeResult.WithConflicts(canMerge.PotentialConflicts);
            }

            // Save current branch
            var currentBranch = await GetCurrentBranchAsync(projectFolder);

            try
            {
                // Checkout target branch
                if (!await CheckoutBranchAsync(projectFolder, targetBranch))
                {
                    return MergeResult.Failed($"Failed to checkout {targetBranch}");
                }

                // Perform merge with merge commit (--no-ff ensures merge commit even if fast-forward possible)
                var mergeResult = await RunGitCommandAsync(projectFolder, "merge", "--no-ff", "-m", $"Merge branch '{sourceBranch}' into {targetBranch}", sourceBranch);

                if (mergeResult.Success)
                {
                    // Get the merge commit hash
                    var hashResult = await RunGitCommandAsync(projectFolder, "rev-parse", "HEAD");
                    var hash = hashResult.Output.Trim();

                    _logger.LogInformation("Merged {Source} into {Target}: {Hash}", sourceBranch, targetBranch, hash[..8]);
                    return MergeResult.Successful(hash);
                }
                else
                {
                    // Abort failed merge
                    await RunGitCommandAsync(projectFolder, "merge", "--abort");
                    return MergeResult.Failed(mergeResult.Error);
                }
            }
            finally
            {
                // Restore original branch if different from target
                if (!string.IsNullOrEmpty(currentBranch) && currentBranch != targetBranch)
                {
                    await CheckoutBranchAsync(projectFolder, currentBranch);
                }
            }
        }

        /// <summary>
        /// Aborts a merge in progress
        /// </summary>
        public async Task<bool> AbortMergeAsync(string projectFolder)
        {
            var result = await RunGitCommandAsync(projectFolder, "merge", "--abort");
            return result.Success;
        }

        /// <summary>
        /// Deletes a branch (after successful merge)
        /// </summary>
        public async Task<bool> DeleteBranchAsync(string projectFolder, string branchName, bool force = false)
        {
            var flag = force ? "-D" : "-d";
            var result = await RunGitCommandAsync(projectFolder, "branch", flag, branchName);
            if (result.Success)
            {
                _logger.LogInformation("Deleted branch {Branch}", branchName);
            }
            return result.Success;
        }

        /// <summary>
        /// Sanitizes a feature name for use as a branch name
        /// </summary>
        public string SanitizeBranchName(string name)
        {
            // Convert to lowercase, replace spaces and special chars with hyphens
            var sanitized = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9]+", "-");
            // Remove leading/trailing hyphens
            sanitized = sanitized.Trim('-');
            // Limit length
            if (sanitized.Length > 50)
            {
                sanitized = sanitized[..50].TrimEnd('-');
            }
            return sanitized;
        }

        /// <summary>
        /// Creates a feature branch name from feature ID and name
        /// Format: feature/{id}-{sanitized-name}
        /// </summary>
        public string CreateFeatureBranchName(string featureId, string featureName)
        {
            // Use first 8 chars of ID for brevity
            var shortId = featureId.Length > 8 ? featureId[..8] : featureId;
            var sanitizedName = SanitizeBranchName(featureName);
            return $"feature/{shortId}-{sanitizedName}";
        }

        /// <summary>
        /// Whether a working tree holds changes no commit has: modified, staged or untracked files (TASK-168). Null when
        /// git cannot tell, which a caller deciding whether to delete the tree treats as "yes".
        /// </summary>
        public async Task<bool?> HasUncommittedChangesAsync(string workingTree)
        {
            if (!Directory.Exists(workingTree))
                return false;
            var result = await RunGitCommandAsync(workingTree, "status", "--porcelain");
            return result.Success ? !string.IsNullOrWhiteSpace(result.Output) : null;
        }

        /// <summary>
        /// Gets the git status (staged, unstaged, untracked files)
        /// </summary>
        public async Task<string> GetStatusAsync(string projectFolder)
        {
            var result = await RunGitCommandAsync(projectFolder, "status", "--short");
            return result.Success ? result.Output : result.Error;
        }

        /// <summary>
        /// Gets the diff between a branch and main (or another target branch)
        /// </summary>
        public async Task<(string Diff, string Stat, int FilesChanged)> GetBranchDiffAsync(string projectFolder, string sourceBranch, string targetBranch = "main")
        {
            // Get diff stat (summary)
            var statResult = await RunGitCommandAsync(projectFolder, "diff", "--stat", $"{targetBranch}...{sourceBranch}");
            var stat = statResult.Success ? statResult.Output : "";

            // Get actual diff (limited to avoid huge output)
            var diffResult = await RunGitCommandAsync(projectFolder, "diff", $"{targetBranch}...{sourceBranch}");
            var diff = diffResult.Success ? diffResult.Output : "";

            // Count files changed
            var numstatResult = await RunGitCommandAsync(projectFolder, "diff", "--numstat", $"{targetBranch}...{sourceBranch}");
            var filesChanged = numstatResult.Success
                ? numstatResult.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
                : 0;

            return (diff, stat, filesChanged);
        }

        /// <summary>The longest patch kept for one file, and for a whole branch diff (TASK-156).</summary>
        public const int MaxFilePatchChars = 200_000;
        public const int MaxDiffChars = 2_000_000;

        /// <summary>
        /// Every local branch but <paramref name="baseBranch"/>, newest commit first, with its distance from the base and
        /// whether it merges cleanly (TASK-156). Read-only: the merge is computed by <c>git merge-tree --write-tree</c>,
        /// which touches neither the working tree nor the index (unlike <see cref="CanMergeBranchAsync"/>, which checks
        /// out the base to try it). An empty list when the folder is not a repository.
        /// </summary>
        public async Task<List<BranchSummary>> ListBranchesAsync(string projectFolder, string baseBranch = "main")
        {
            var branches = new List<BranchSummary>();
            if (!await IsRepositoryAsync(projectFolder))
                return branches;

            var refs = await RunGitCommandAsync(projectFolder, "for-each-ref", "--sort=-committerdate",
                "--format=%(refname:short)%09%(objectname:short)%09%(committerdate:iso-strict)%09%(subject)", "refs/heads");
            if (!refs.Success)
                return branches;

            foreach (var line in refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t');
                if (parts.Length < 4 || parts[0] == baseBranch)
                    continue;
                var name = parts[0];

                int ahead = 0, behind = 0;
                var counts = await RunGitCommandAsync(projectFolder, "rev-list", "--left-right", "--count", $"{baseBranch}...{name}");
                var nums = counts.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (counts.Success && nums.Length == 2)
                {
                    int.TryParse(nums[0], out behind);
                    int.TryParse(nums[1], out ahead);
                }

                var (clean, conflicts) = await CheckMergeAsync(projectFolder, name, baseBranch);
                var feature = Regex.Match(name, @"^feature/([^-]+)-(.+)$");
                branches.Add(new BranchSummary
                {
                    Name = name,
                    Ahead = ahead,
                    Behind = behind,
                    LastCommitHash = parts[1],
                    LastCommitDate = DateTime.TryParse(parts[2], out var date) ? date.ToUniversalTime() : null,
                    LastCommitMessage = string.Join("\t", parts.Skip(3)),
                    MergesCleanly = clean,
                    Conflicts = conflicts,
                    FeatureId = feature.Success ? feature.Groups[1].Value : null,
                    FeatureName = feature.Success ? feature.Groups[2].Value.Replace("-", " ") : null
                });
            }
            return branches;
        }

        /// <summary>
        /// Whether <paramref name="branch"/> merges into <paramref name="baseBranch"/> cleanly, and the conflicting files if
        /// not, without touching the working tree (<c>git merge-tree --write-tree</c>, git 2.38+). Null when git cannot tell.
        /// </summary>
        public async Task<(bool? Clean, List<string> Conflicts)> CheckMergeAsync(string projectFolder, string branch, string baseBranch = "main")
        {
            var result = await RunGitCommandAsync(projectFolder, "merge-tree", "--write-tree", "--name-only", "--no-messages", baseBranch, branch);
            var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
            // The first line is the merged tree's id; a conflicted merge lists the conflicted files after it (exit code 1)
            if (lines.Count == 0 || !Regex.IsMatch(lines[0], "^[0-9a-f]{40,64}$"))
                return (null, new List<string>());
            return result.Success ? (true, new List<string>()) : (false, lines.Skip(1).Distinct().ToList());
        }

        /// <summary>
        /// A branch's changes against the base, <c>git diff base...branch</c> (what merging would bring), file by file:
        /// each file's status, added and deleted lines, and its own part of the unified diff (TASK-156). Patches over
        /// <see cref="MaxFilePatchChars"/> are cut; past <see cref="MaxDiffChars"/> in all, later files carry none.
        /// Null when <paramref name="branch"/> is not a local branch of the repository.
        /// </summary>
        public async Task<BranchDiff?> GetBranchFilesAsync(string projectFolder, string branch, string baseBranch = "main")
        {
            if (!await BranchExistsAsync(projectFolder, branch))
                return null; // only a real branch name ever reaches git as a revision, never an option

            var range = $"{baseBranch}...{branch}";
            var nameStatus = await RunGitCommandAsync(projectFolder, "diff", "--name-status", "-M", range);
            var numstat = await RunGitCommandAsync(projectFolder, "diff", "--numstat", "-M", range);
            var diff = await RunGitCommandAsync(projectFolder, "diff", "--no-color", "-M", range);

            var counts = new Dictionary<string, (int Added, int Deleted, bool Binary)>();
            foreach (var line in numstat.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t');
                if (parts.Length < 3) continue;
                var binary = parts[0] == "-";
                int.TryParse(parts[0], out var added);
                int.TryParse(parts[1], out var deleted);
                counts[NumstatPath(parts[2])] = (added, deleted, binary);
            }

            var patches = SplitPatches(diff.Output);
            var files = new List<BranchFileChange>();
            var total = 0;
            var truncated = false;
            foreach (var line in nameStatus.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t');
                if (parts.Length < 2) continue;
                var code = parts[0];
                var path = parts[^1];
                var oldPath = parts.Length > 2 ? parts[1] : null;
                counts.TryGetValue(path, out var c);
                patches.TryGetValue(path, out var patch);
                patch ??= "";
                var cut = patch.Length > MaxFilePatchChars;
                if (cut) patch = patch[..MaxFilePatchChars];
                if (total + patch.Length > MaxDiffChars)
                {
                    truncated = true;
                    patch = "";
                    cut = true;
                }
                total += patch.Length;
                files.Add(new BranchFileChange
                {
                    Path = path,
                    OldPath = oldPath,
                    Status = code[0] switch
                    {
                        'A' => "Added", 'M' => "Modified", 'D' => "Deleted", 'R' => "Renamed", 'C' => "Copied", _ => "Changed"
                    },
                    Added = c.Added,
                    Deleted = c.Deleted,
                    Binary = c.Binary,
                    Patch = patch,
                    Truncated = cut
                });
            }
            return new BranchDiff { Branch = branch, Base = baseBranch, Files = files, Truncated = truncated };
        }

        /// <summary>
        /// Whether <paramref name="branch"/> is one of the repository's local branches — checked before a name from a
        /// request reaches git, so it can only ever be a revision, never an option (TASK-156, TASK-157).
        /// </summary>
        public async Task<bool> BranchExistsAsync(string projectFolder, string branch)
        {
            if (string.IsNullOrWhiteSpace(branch) || !await IsRepositoryAsync(projectFolder))
                return false;
            var known = await RunGitCommandAsync(projectFolder, "for-each-ref", "--format=%(refname:short)", "refs/heads");
            return known.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(b => b.TrimEnd('\r') == branch);
        }

        /// <summary>A numstat path: a rename shows as <c>dir/{old =&gt; new}/f</c> or <c>old =&gt; new</c>; the new path is wanted.</summary>
        private static string NumstatPath(string path)
        {
            var brace = Regex.Match(path, @"^(.*)\{(.*) => (.*)\}(.*)$");
            if (brace.Success)
                return (brace.Groups[1].Value + brace.Groups[3].Value + brace.Groups[4].Value).Replace("//", "/");
            var arrow = path.IndexOf(" => ", StringComparison.Ordinal);
            return arrow >= 0 ? path[(arrow + 4)..] : path;
        }

        /// <summary>A unified diff split at each <c>diff --git a/x b/y</c> line, keyed by the new path.</summary>
        private static Dictionary<string, string> SplitPatches(string diff)
        {
            var patches = new Dictionary<string, string>();
            string? path = null;
            var current = new StringBuilder();
            foreach (var raw in diff.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var header = Regex.Match(line, @"^diff --git a/(.+) b/(.+)$");
                if (header.Success)
                {
                    if (path != null) patches[path] = current.ToString().TrimEnd('\n');
                    path = header.Groups[2].Value;
                    current.Clear();
                }
                if (path != null) current.Append(line).Append('\n');
            }
            if (path != null) patches[path] = current.ToString().TrimEnd('\n');
            return patches;
        }

        /// <summary>
        /// Gets the commit log between two branches
        /// </summary>
        public async Task<List<(string Sha, string Message, string Author, DateTime Date)>> GetBranchLogAsync(string projectFolder, string sourceBranch, string targetBranch = "main")
        {
            var result = await RunGitCommandAsync(projectFolder, "log", "--oneline", "--format=%H|%s|%an|%aI", $"{targetBranch}..{sourceBranch}");
            var commits = new List<(string Sha, string Message, string Author, DateTime Date)>();

            if (!result.Success) return commits;

            foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|', 4);
                if (parts.Length >= 4)
                {
                    DateTime.TryParse(parts[3], out var date);
                    commits.Add((parts[0], parts[1], parts[2], date));
                }
            }

            return commits;
        }

        /// <summary>
        /// Creates a git worktree for a branch, enabling parallel work on different branches.
        /// Returns the worktree path if successful, null otherwise.
        /// </summary>
        public async Task<string?> CreateWorktreeAsync(string projectFolder, string branchName, string? worktreePath = null)
        {
            if (!await IsRepositoryAsync(projectFolder))
                return null;

            // Default worktree path: .worktrees/{sanitized-branch-name}
            worktreePath ??= Path.Combine(projectFolder, ".worktrees", SanitizeBranchName(branchName));

            // If worktree already exists and is valid, reuse it
            if (Directory.Exists(worktreePath))
            {
                var checkResult = await RunGitCommandAsync(worktreePath, "rev-parse", "--git-dir");
                if (checkResult.Success)
                {
                    _logger.LogDebug("Reusing existing worktree at {Path} for branch {Branch}", worktreePath, branchName);
                    // Make sure it's on the right branch
                    await RunGitCommandAsync(worktreePath, "checkout", branchName);
                    return worktreePath;
                }
                // Invalid worktree, clean it up
                await RemoveWorktreeAsync(projectFolder, worktreePath);
            }

            // Create the worktree directory's parent if needed
            var parentDir = Path.GetDirectoryName(worktreePath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var result = await RunGitCommandAsync(projectFolder, "worktree", "add", worktreePath, branchName);
            if (result.Success)
            {
                // Verify the worktree was actually created on disk
                if (!Directory.Exists(worktreePath))
                {
                    _logger.LogError("git worktree add reported success but directory does not exist: {Path}", worktreePath);
                    return null;
                }

                _logger.LogInformation("Created worktree at {Path} for branch {Branch}", worktreePath, branchName);
                return worktreePath;
            }

            _logger.LogError("Failed to create worktree for {Branch}: {Error}", branchName, result.Error);
            return null;
        }

        /// <summary>
        /// Removes a git worktree
        /// </summary>
        public async Task<bool> RemoveWorktreeAsync(string projectFolder, string worktreePath)
        {
            // First try git worktree remove (clean removal)
            var result = await RunGitCommandAsync(projectFolder, "worktree", "remove", worktreePath, "--force");
            if (result.Success)
            {
                _logger.LogDebug("Removed worktree at {Path}", worktreePath);
                return true;
            }

            // Fallback: manually remove and prune
            try
            {
                if (Directory.Exists(worktreePath))
                {
                    Directory.Delete(worktreePath, recursive: true);
                }
                await RunGitCommandAsync(projectFolder, "worktree", "prune");
                _logger.LogDebug("Force-removed worktree at {Path}", worktreePath);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove worktree at {Path}", worktreePath);
                return false;
            }
        }

        /// <summary>
        /// Prunes stale git worktrees for a project directory.
        /// Removes orphaned .worktrees/ entries that may remain after a server crash.
        /// </summary>
        public async Task PruneStaleWorktreesAsync(string projectFolder)
        {
            if (!await IsRepositoryAsync(projectFolder))
                return;

            var worktreesDir = Path.Combine(projectFolder, ".worktrees");
            if (!Directory.Exists(worktreesDir))
                return;

            // Run git worktree prune to clean up stale entries from git's tracking
            await RunGitCommandAsync(projectFolder, "worktree", "prune");

            // Check each remaining worktree subdirectory
            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(worktreesDir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enumerate worktrees directory: {Path}", worktreesDir);
                return;
            }

            foreach (var dir in subdirs)
            {
                // Verify if the worktree is still valid by checking git
                var checkResult = await RunGitCommandAsync(dir, "rev-parse", "--git-dir");
                if (!checkResult.Success)
                {
                    _logger.LogInformation("Removing orphaned worktree: {Path}", dir);
                    await RemoveWorktreeAsync(projectFolder, dir);
                }
            }

            // Remove .worktrees/ if now empty
            try
            {
                if (Directory.Exists(worktreesDir) && Directory.GetFileSystemEntries(worktreesDir).Length == 0)
                {
                    Directory.Delete(worktreesDir);
                }
            }
            catch { /* best effort */ }
        }

        /// <summary>
        /// Runs a git command and returns the result.
        /// Acquires a per-directory semaphore to prevent concurrent git operations
        /// on the same repository, avoiding .git/index.lock contention.
        /// </summary>
        private async Task<(bool Success, string Output, string Error)> RunGitCommandAsync(string workingDirectory, params string[] args)
        {
            var repoLock = GetRepoLock(workingDirectory);
            await repoLock.WaitAsync();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                foreach (var arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }

                using var process = Process.Start(psi);
                if (process == null)
                {
                    return (false, "", "Failed to start git process");
                }

                var output = await process.StandardOutput.ReadToEndAsync();
                var error = await process.StandardError.ReadToEndAsync();

                await process.WaitForExitAsync();

                return (process.ExitCode == 0, output, error);
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
            finally
            {
                repoLock.Release();
            }
        }
    }
}
