---
id: TASK-341
parent: STORY-061
feature: null
status: in-progress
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

- [ ] A `WorktreeManager` class owns a feature's worktree (setup, use count, release by TASK-168's rules), with its
      own tests; `Drake` and `TaskCompletionPipeline` use it
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; the only todo task left in the pool (the last of the five CR-42 seams, after TASK-340)
