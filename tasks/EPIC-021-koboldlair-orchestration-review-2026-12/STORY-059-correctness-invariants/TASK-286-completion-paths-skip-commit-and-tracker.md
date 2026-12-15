---
id: TASK-286
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-8, CR-9, CR-10]
pr: null
github-issue: null
jira-key: null
---

# Orphan recovery, a failed commit and WAL replay each finish a task outside the one completion path

## Context

`SyncTaskFromKoboldAsync` is the path a finished task normally takes: WAL, acceptance, verification, handoff note,
commit. Three other places end a task without it.

- **CR-8.** Orphan recovery (`Drake.cs:4434-4470`) marks a task with a Completed plan Done through
  `_taskTracker.UpdateTask`: no WAL entry, no commit, no verification, no handoff note. Its uncommitted work stays
  in the worktree, where a later task's `git add -A` takes it into the wrong commit.
- **CR-9.** A failed commit (`Drake.cs:1939-1961`) sets `task.Status = Failed` directly: no WAL, no `SetError`, no
  `ErrorCategory`. The text then classifies as transient, so a git problem buys up to five full reruns.
- **CR-10, plausible.** WAL replay (`Drake.cs:4511`) turns a Done without `CommitSha` into Failed. After a crash
  between the commit and the save, the rerun finds nothing to commit and fails again; a project without git never
  has a `CommitSha`, so every replayed Done is demoted. Reproduce first.

## Acceptance criteria

- [ ] Orphan recovery finishes a task through the same completion path as a live run (verification, note, commit)
- [ ] A failed commit goes through `UpdateTaskWithWalAsync` with a permanent error category and is not retried as
      transient
- [ ] CR-10 is reproduced or shown not to happen; if real, replay checks whether HEAD already holds the task's
      commit, and a project without git is not demoted
- [ ] Regression tests for each confirmed case

## Out of scope

- Extracting the completion path into its own class (TASK-310), though this fix may start it

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-286` — leave empty until then._
