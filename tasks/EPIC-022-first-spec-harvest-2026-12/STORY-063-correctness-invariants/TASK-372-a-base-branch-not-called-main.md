---
id: TASK-372
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-28
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# An imported repository whose main branch is not called main

## Context

Found while fixing TASK-355, by reading the code; not reproduced by running it.

- The Git tab lists, compares and merges against `GitEndpoints.BaseBranch`, always `main`
  (`DraCode.KoboldLair.Server/Api/GitEndpoints.cs`), and `ProjectGit.ServerOptions` sets the same default for Sentinel's
  tools. `ProjectService.RecordMergeInChangelogAsync` assumes it too.
- In a repository on `master` or `develop`, `GitService.ListBranchesAsync` compares every branch with a `main` that does not
  exist, and git's error is not handled. Since TASK-355 an imported project's finished features wait on branches there, so
  the person cannot review or merge them from the app.

## Acceptance criteria

- [x] A project's base branch is its repository's own, for the Git tab, merges, Sentinel's tools and the CHANGELOG entry
- [x] A project KoboldLair creates keeps `main`
- [x] Tests: list, compare and merge a feature branch in a repository on `master`

## Out of scope

- Choosing another base branch per project

## Human test plan

N/A — covered by `GitEndpointsTests`, `SentinelGitToolsTests` and the Git tab's browser test (`git.spec.ts`).

## Implementation plan

`ProjectGit.GetBaseBranchAsync` settles the base each time it is needed: `origin`'s default branch when it is here too, else
the first of `main`, `master`, `develop` and `trunk`, else the checked-out branch. Nothing is stored.

- Birko's agent tools take one default branch for every repository, so `BaseBranchTool` fills in the target when a call names
  none.
- The ready-to-merge notification no longer names a branch.
- Feature branches still start from the checked-out branch, as before.
