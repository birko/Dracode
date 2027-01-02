using Birko.VersionControl.Git;
using Birko.Security.AspNetCore;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// A project's branches over REST, for the workspace's Git tab (TASK-156, FEATURE-026 D20) — what Sentinel's git tools
/// give in the chat: <c>GET /projects/{id}/git/branches</c> lists the branches other than the repository's base
/// (<see cref="ProjectGit.GetBaseBranchAsync"/>: main, master, …; TASK-372) with how far ahead and behind it each is and whether it merges cleanly; <c>GET /projects/{id}/git/branches/{name}/diff</c> gives a branch's
/// changes against the base file by file (the name URL-encoded, as branch names hold slashes). Git runs in the project's git
/// root (an imported project's source path). The two reads check nothing out and write nothing; the merge (TASK-157,
/// manage-projects permission) merges a branch into the base and deletes it, or answers 409 with the conflicting files
/// without touching the repository. Owner-scoped like <c>/projects</c>: another owner's project, or a branch the
/// repository does not have, is 404.
/// </summary>
public static class GitEndpoints
{
    public static RouteGroupBuilder MapGitEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/projects/{id}/git/branches", async (string id, ICurrentUser user, ProjectService projects, GitService git) =>
            {
                var folder = GitFolder(id, user, projects);
                if (folder is null)
                    return Results.NotFound();
                // Without git there is nothing to list, and every call to it throws (TASK-405)
                if (!await git.IsGitInstalledAsync())
                    return Results.Ok(new { repository = false, gitInstalled = false, baseBranch = git.DefaultBranch, branches = Array.Empty<object>() });
                var repository = await git.IsRepositoryAsync(folder);
                var baseBranch = await git.GetBaseBranchAsync(folder);
                var branches = repository ? await git.ListBranchReviewsAsync(folder, baseBranch) : [];
                return Results.Ok(new { repository, gitInstalled = true, baseBranch, branches });
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        api.MapGet("/projects/{id}/git/branches/{name}/diff", async (string id, string name, ICurrentUser user,
                ProjectService projects, GitService git) =>
            {
                var folder = GitFolder(id, user, projects);
                if (folder is null || !await git.IsGitInstalledAsync())
                    return Results.NotFound();
                var diff = await git.GetBranchReviewAsync(folder, Uri.UnescapeDataString(name), await git.GetBaseBranchAsync(folder));
                return diff is null ? Results.NotFound() : Results.Ok(diff);
            })
            .RequirePermission(KoboldLairPermissionChecker.ViewOwn);

        // POST /projects/{id}/git/branches/{name}/merge — merge into the base and delete the branch (TASK-157). The merge is
        // checked read-only first (git merge-tree), so a conflict answers 409 with the files before git touches the
        // repository; a clean branch goes through GitService.MergeBranchAsync, as Sentinel's git_merge does.
        api.MapPost("/projects/{id}/git/branches/{name}/merge", async (string id, string name, ICurrentUser user,
                ProjectService projects, GitService git, ProjectNotificationService notifications) =>
            {
                var project = projects.GetProject(id);
                if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
                    return Results.NotFound();
                var folder = projects.ResolveProjectFolder(project);
                if (!await git.IsGitInstalledAsync())
                    return Results.Conflict(new { error = "git_missing", message = "Git is not installed on the server.", conflicts = new List<string>() });
                var branch = Uri.UnescapeDataString(name);
                var baseBranch = folder is null ? null : await git.GetBaseBranchAsync(folder);
                if (folder is null || baseBranch is null || branch == baseBranch || !await git.HasBranchAsync(folder, branch))
                    return Results.NotFound();

                var (clean, conflicts) = await git.TryCheckMergeAsync(folder, branch, baseBranch);
                if (clean == false)
                    return Results.Conflict(new { error = "conflicts", message = $"{branch} does not merge into {baseBranch} cleanly.", conflicts });

                GitMergeResult merge;
                try { merge = await git.MergeAsync(folder, branch, baseBranch); }
                catch (Exception ex) when (ex is InvalidOperationException or GitCommandException)
                {
                    // A dirty working tree, or git refusing: nothing was merged
                    return Results.Conflict(new { error = "merge_failed", message = ex.Message, conflicts = new List<string>() });
                }
                if (!merge.Merged)
                    return Results.Conflict(new { error = "conflicts", message = $"{branch} does not merge into {baseBranch} cleanly.", conflicts = merge.Conflicts });

                // The feature goes into the project's changelog (TASK-216)
                var changelog = await projects.RecordMergeInChangelogAsync(project, branch, baseBranch);
                var deleted = await git.TryDeleteMergedBranchAsync(folder, branch, baseBranch);
                // Its "ready to merge" notification is done with: it leaves the bell and Needs you (TASK-147)
                notifications.RetireFeatureBranch(project.Name, branch);
                return Results.Ok(new { merged = true, branch, mergeCommit = merge.MergeCommitSha, deleted, changelog });
            })
            .RequirePermission(KoboldLairPermissionChecker.ManageProjects);

        return api;
    }

    /// <summary>The git root of a project the caller can see; null for an unknown or another owner's project.</summary>
    private static string? GitFolder(string id, ICurrentUser user, ProjectService projects)
    {
        var project = projects.GetProject(id);
        if (project is null || !user.CanAccess(project.OwnerId, KoboldLairPermissionChecker.ViewAll))
            return null;
        return projects.ResolveProjectFolder(project);
    }
}
