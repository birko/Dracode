---
id: TASK-405
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-11, SH-12, SH-189, SH-190, SH-223, SH-224, SH-225]
pr: null
github-issue: null
jira-key: null
---

# Git: other staged work in a commit, and unclear refusals

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-11 (P3).** A merge git refuses for a reason other than conflicts is shown as a conflict with an empty file list.
  - Where: `DraCode.KoboldLair.Client/src/views/git-tab.ts:281`
  - When: Merging from the Git tab when git refuses, e.g. a local change the merge would overwrite.
  - Fix: Use 'conflict' only when error is 'conflicts'; show anything else as failed.
- **SH-12 (P3).** The result of a merge can appear under a different branch.
  - Where: `DraCode.KoboldLair.Client/src/views/git-tab.ts:281`
  - When: Clicking another branch while a merge request is still running, and the merge is refused (or succeeds, closing the opened diff).
  - Fix: Keep the branch in the merge state and apply the result only to that branch.
- **SH-189 (P3).** A merged feature is written above the "## [Unreleased]" heading when the changelog has no "## " heading, and recorded twice on the next merge.
  - Where: `DraCode.KoboldLair/Services/ProjectChangelog.cs:37`
  - When: A feature is merged in a layer-on project whose own CHANGELOG.md has no '## ' heading.
  - Needs: lifecycle layer on for a repository with its own changelog
  - Fix: Find the Unreleased heading again after inserting it, instead of computing start.
- **SH-190 (P3).** The lifecycle and changelog commits also take whatever else was already staged, not exactly the files written.
  - Where: `DraCode.KoboldLair/Services/ProjectGit.cs:126`
  - When: The person has staged changes in the repository when a layer refresh or changelog commit runs.
  - Needs: commits on for an imported project (off by default there), or a person staging files in a created project's folder
  - Fix: Commit only the given paths (git commit --only -- files) through a path list in Birko's CommitAsync.
- **SH-223 (P3).** Git routes answer 500 when git is not installed.
  - Where: `DraCode.KoboldLair.Server/Api/GitEndpoints.cs:28`
  - When: Opening the Git tab on a server without git.
  - Needs: git not installed
  - Fix: Answer repository: false when IsGitInstalledAsync is false, and 404/409 on the other two routes.
- **SH-224 (P3).** Committing a list of files also commits anything already staged, though its comment says exactly those files.
  - Where: `DraCode.KoboldLair/Services/ProjectGit.cs:115-127`
  - When: A task's commit in the project folder fails (a hook, an index lock), then the changelog or the lifecycle layer is committed; or a person has staged changes in an imported repository with LifecycleCommits on.
  - Needs: for an imported project, LifecycleCommits on
  - Fix: Commit with the paths given ('git commit --only -- files').
- **SH-225 (P3).** A merged branch is not deleted when the repository is on a branch other than main.
  - Where: `DraCode.KoboldLair.Server/Api/GitEndpoints.cs:77`
  - When: A repository with both main and develop, develop checked out, and a feature merged from the Git tab.
  - Needs: a branch other than the base checked out
  - Fix: After a successful merge into the base, delete with force once the branch is confirmed an ancestor of the base.

## Acceptance criteria

- [x] SH-11 no longer happens
- [x] SH-12 no longer happens
- [x] SH-189 no longer happens
- [x] SH-190 no longer happens
- [x] SH-223 no longer happens
- [x] SH-224 no longer happens
- [x] SH-225 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests, the Git tab's in a browser.

## Implementation plan

1. SH-11, SH-12: the Git tab shows a conflict only when the server answers `conflicts`, and keeps a merge's state per branch.
2. SH-189: the changelog entry is placed from the Unreleased heading itself, also when that was just added.
3. SH-190, SH-224: `ProjectGit.CommitFilesAsync` commits only the files given when something else is staged (`git commit --only`); otherwise it goes through Birko's commit, under its lock.
4. SH-223: the routes ask for git first: `gitInstalled: false` on the list, 404 on a diff, 409 `git_missing` on a merge.
5. SH-225: a merged branch is deleted when the base holds all of it, whatever is checked out (`TryDeleteMergedBranchAsync`).
