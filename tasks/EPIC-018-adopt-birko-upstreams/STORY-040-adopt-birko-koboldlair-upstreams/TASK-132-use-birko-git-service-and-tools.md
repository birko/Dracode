---
id: TASK-132
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use the Birko git service and tools; delete GitService and the four git tools

## Context

`Services/GitService.cs` (765), `Models/Git/GitBranch.cs` (141), `GitStatusTool`, `GitDiffTool`, `GitCommitTool`, `GitMergeTool`. ⚠ `RunGitCommandAsync` can deadlock on a large stderr and has no timeout — live until this lands.

Framework side: Birko TASK-534 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Drake commit / merge / worktree flow on the framework service
- [x] Sentinel's git tools are the framework tools, wired with DraCode's project lookup
- [x] `CreateFeatureBranchName` stays in DraCode
- [x] Local files deleted

## Out of scope

- The framework change itself (Birko TASK-534)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-02:

- **Birko first** for what Birko's service lacked: the Git tab's branch list and per-file diff, and an after-merge hook
  on `GitMergeTool`, so a merge through Dragon still records the CHANGELOG. These came as Birko TASK-1049 (7326bab2).
- **Merging beside local changes:** a project's repository is its project folder, which holds KoboldLair's own ever-
  changing files, so Birko's strict refusal of a dirty tree would block nearly every merge. The user chose a Birko
  opt-in: `MergeWithLocalChanges` (TASK-1051, 93b9670f), which DraCode turns on. Git judges the local changes, and a
  merge that would overwrite one is refused with nothing changed.
- The migration was done in one pass once Birko had landed, so no second git service ever ran beside the first.

## Notes

- **Done 2026-12-02.** DraCode's `GitService` (765 lines), `GitBranch`, and the four git tools are deleted.
- **`ProjectGit`** holds DraCode's use of Birko's `GitService`, adding no git command of its own:
  - answers that never throw, where callers act on created or not: branch, worktree, worktree removal, prune, branch
    deletion;
  - `HasUncommittedChangesAsync`, false for a folder that is gone, as before;
  - the commit with KoboldLair's author (`Kobold-{type}`, `…@koboldlair.local`) and its three outcomes;
  - `CreateFeatureBranchName` (Birko's sanitizer, the same rule);
  - the Git tab's branch list (with the merge check, the short hash and the feature from `feature/{id}-{name}`) and its
    per-file diff, in the JSON the client already reads.
- **Server:** `GitService` is registered with `DefaultBranch = "main"` and `MergeWithLocalChanges = true`. The merge
  endpoint maps a refusal (dirty-tree overwrite, or git refusing) to 409 `merge_failed` with git's message.
- **Sentinel:**
  - It offers Birko's four tools with its project lookup. Its merge hook calls DraCode's changelog step and says
    "Recorded in the project's CHANGELOG."
  - `CreateTools` offers no tools on the base constructor's first pass; `RebuildTools` builds them once the service is
    set. Birko's tools refuse a null service, where DraCode's quietly took one.
  - Its prompt no longer lists the old tool actions (tools document themselves): it gives the process instead.
- **Found on the way:**
  - Birko moved `[UtcField]` (TASK-1047): `StoredTimesStayUtcTests` names `UtcFieldAttribute`. That fix shipped with
    TASK-128.
  - Birko's `RemoveWorktreeAsync` uses `--force`. Drake's keep-the-work rule (TASK-168) stays its own check, before
    removal.
- **Tests.**
  - `SentinelGitToolsTests` (3): Birko's four tools; a merge through `git_merge` calls the hook with the project and
    branch and says so; an unknown project is refused.
  - `GitEndpointsTests` gained a test: a merge beside an untouched local change goes through and leaves it; one that
    would overwrite a local change is 409 with git's reason, HEAD unchanged, the change and the branch kept.
  - The existing worktree, ad-hoc run, project and Git-tab tests moved onto Birko's service.
  - Mutations: Sentinel without the hook fails the merge test; the opt-in off fails 3 Git-tab tests.
  - Full suite 1008/1008.
- **Human test:** N/A, as planned. The Git tab's tests run real git repositories end to end.
