---
id: TASK-341
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-340]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake worktree manager: feature branch worktrees in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`SetupFeatureBranchWorktreeAsync`, `AcquireWorktree`, `ReleaseWorktreeAsync`, `CleanupWorktreeAsync`,
`ProjectHasRepositoryAsync`, `GetProjectFolder` and `ResolveFeatureBranch` (TASK-168's keep-or-remove rules).

## Acceptance criteria

- [x] A `WorktreeManager` class owns a feature's worktree (setup, use count, release by TASK-168's rules), with its
      own tests; `Drake` and `TaskCompletionPipeline` use it
- [x] No behaviour change: the existing suite passes unchanged
- [x] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Outcome

A Drake's feature worktrees now live in `Orchestrators/WorktreeManager.cs`. It covers where the project's repository
lives, the worktree of a task's feature branch, how many runs use each worktree, and whether a run's end removes it
(TASK-168's rules). It is built over its Drake like the other seams.
- **Moved verbatim:** `ResolveFeatureBranch`, `ProjectHasRepositoryAsync`, `SetupFeatureBranchWorktreeAsync`, the
  `_worktreeUsers` count with `AcquireWorktree` and `ReleaseWorktreeAsync`, `CleanupWorktreeAsync` and
  `GetProjectFolder`.
- **Who calls it:** `TaskCompletionPipeline` (the commit folder and orphan recovery) calls the manager directly. Drake
  keeps wrappers for `ResolveFeatureBranch` (public, used by tests) and for `SetupFeatureBranchWorktreeAsync`,
  `AcquireWorktree` and `ReleaseWorktreeAsync` (its own runs and `DrakeWorktreeTests`). The constructor's WAL replay asks
  the manager whether the project has a repository.
- **Widened:** only `LoadSpecificationAsync`, from private to internal. The other members the manager reads were already
  internal.
- **Doc comments:** a stack of three summaries sat above `ResolveFeatureBranch`. The worktree one moved onto
  `SetupFeatureBranchWorktreeAsync`. "Commits changes to git when a task is completed" belonged to the commit, which
  TASK-310 moved into the pipeline, so it was dropped.

**Behaviour:** none changed. With the move alone, the existing suite passed unchanged at 1862/1862. The normalised-line
comparison with the pre-move files differs only by the new class's header, constructor and field, Drake's wrappers, and
the dropped stray summary.

**Tests:** `WorktreeManagerTests` (6). Full suite 1868/1868; the solution builds.

**Proved the guards can fail:** 12 mutations, each failing 1–3 of 119–120 filtered tests:
- caught only by the new tests (6): a failed commit not keeping the worktree, a parked task not keeping it, the
  sidecar's branch ignored, an imported project's source ignored, a repository always assumed, and orphan recovery never
  releasing its worktree;
- also caught by existing tests (6): other runs of the feature ignored, uncommitted work not kept, acquire counting
  nothing, never removing a clean worktree (`DrakeWorktreeTests`), the feature id not matched
  (`WyvernFeatureLinkingTests`), and no git service read as a repository (`CompletionPathTests`).

The orphan-release mutation survived the first run, because nothing tested the pipeline giving its worktree back. The
orphan test was added for it.

**Judgement calls:**
- `GetProjectFolder` has no Drake wrapper: its only callers were the moved code and the pipeline.
- `ProjectHasRepositoryAsync` has none either: its only caller is the constructor's replay.
- Flagged, not fixed: none.

## Progress log

- step 2 — picked; the only todo task left in the pool (the last of the five CR-42 seams, after TASK-340)
- step 3 — verified: held as written
- step 3b — not planned as a separate draft: three files, the moves named by the task; worked from its Context and the seam pattern of TASK-337–340
- step 4 — layer: local
- step 5 — fix in WorktreeManager.cs, Drake.cs, TaskCompletionPipeline.cs; tests in WorktreeManagerTests.cs; existing suite 1862/1862 with the move alone, full suite 1868/1868
- step 6 — 12 mutations, each failed 1–3 tests; fix-dependent = WorktreeManagerTests; contract pins = DrakeWorktreeTests, WyvernFeatureLinkingTests, CompletionPathTests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
