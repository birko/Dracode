---
id: TASK-373
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-1, SH-9, SH-10]
pr: null
github-issue: null
jira-key: null
---

# An area waiting on a blocked task stops for good

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-1 (P1).** An area holding a BlockedByFailure task plus an Unassigned task that waits on it is unloaded and never gets a Drake again, so the project stalls.
  - Where: `DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs:574`
  - When: A task fails (even one transient failure) while another area has a task depending on it and a further task depending on that one; the failed task is retried and done, the second area never runs again. reset_blocked helps only once no other area has a live Drake.
  - Fix: Count BlockedByFailure as needing a Drake, or have IsAreaFullyBlocked also test blocked tasks for dependencies that no longer fail.
- **SH-9 (P3).** A finished area with a cancelled task keeps its Drake for the life of the server.
  - Where: `DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs:477`
  - When: An area finishes with at least one cancelled task.
  - Fix: Count Cancelled as finished in the removal check.
- **SH-10 (P3).** Log replay leaves the old retry error on a task it restores to Done.
  - Where: `DraCode.KoboldLair/Orchestrators/TaskStateStore.cs:273`
  - When: A retried task succeeds and the server is killed between the logged Done and the next save.
  - Fix: Call ClearError when a replayed entry is Done without an error.

## Acceptance criteria

- [x] SH-1 no longer happens
- [x] SH-9 no longer happens
- [x] SH-10 no longer happens
- [x] A project whose tasks are all finished goes to verification without a server restart (found while fixing SH-9)
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- `HasTasksNeedingADrake` counts a blocked task, so its area's Drake is made and kept (it holds no work slot meanwhile);
- the removal of a finished area's Drake uses the same test as its creation (`AllFinished`), cancelled tasks included;
- the completion check runs before a cycle starts the areas' work. Run after, it always found every area at work (its
  reload had just begun), so a finished project never went to verification until a restart: 60 cycles, five times;
- a replayed Done clears the task's error.
