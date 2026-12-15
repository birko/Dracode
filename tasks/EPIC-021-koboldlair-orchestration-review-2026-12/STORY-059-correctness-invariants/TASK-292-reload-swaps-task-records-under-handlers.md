---
id: TASK-292
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-20, CR-21, CR-22]
pr: null
github-issue: null
jira-key: null
---

# A Drake's reload replaces its task objects while handlers still hold the old ones, and a removed Drake keeps saving

## Context

- **CR-20, mechanism confirmed, timing plausible.** `Drake.ReloadTasksFromFileAsync` (`Drake.cs:4362`) clears the
  tracker and deserialises new `TaskRecord` objects each cycle. An escalation settled in `Task.Run`
  (`Drake.cs:885`) holds the old object across a long Wyvern or planner call; `RefineEscalatedTaskAsync` then
  rewrites a detached record: the split parts are added, the original is not narrowed and runs again in full. The
  tracker is also empty for a moment between Clear and load, and a reload inside the 2 s save debounce drops
  unsaved changes (a priority, BlockedByFailure).
- **CR-21.** `DrakeFactory.RemoveDrake` (about line 725) does not call `FlushAndCloseAsync`: the save loop and the
  WAL semaphore leak, and the old Drake's late debounced save can overwrite the new Drake's file. TASK-287's churn
  makes this frequent.
- **CR-22, plausible.** `MonitorTasksAsync` (`Drake.cs:2600`) and `ExecuteTaskAsync`'s final sync (about 1346) can
  both enter the Done path for one Kobold, the monitor with no worktree path: a double acceptance check or a commit
  in the wrong folder.

## Acceptance criteria

- [ ] A reload updates records in place by id; no handler is left holding a record the tracker no longer has
- [ ] Handlers that await a model call fetch the task again by id afterwards
- [ ] A reload never drops a change not yet saved
- [ ] Removing a Drake flushes and closes it first
- [ ] One gate per task around the completion sync, so the monitor and the executor cannot both run it
- [ ] Regression test for CR-20: a split settled across a reload narrows the original task

## Out of scope

- Moving the tracker, WAL and save behind one store class (TASK-310)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-292` — leave empty until then._
