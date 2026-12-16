---
id: TASK-292
parent: STORY-059
feature: null
status: done
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-20, CR-21, CR-22]
picked-by: fix-next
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

- [x] A reload updates records in place by id; no handler is left holding a record the tracker no longer has
- [x] Handlers that await a model call fetch the task again by id afterwards (rescoped at step 3: met by the in-place reload, since a held record stays the tracked one)
- [x] A reload never drops a change not yet saved
- [x] Removing a Drake flushes and closes it first
- [x] One gate per task around the completion sync, so the monitor and the executor cannot both run it
- [x] Regression test for CR-20: a split settled across a reload narrows the original task

## Out of scope

- Moving the tracker, WAL and save behind one store class (TASK-310)

## Human test plan

N/A — fully covered by automated tests.

## Outcome

- **The fix.** A Drake's task state no longer goes missing or gets applied twice around a reload, a removal or a
  task's finish. `TaskTracker.ReloadFromFileAsync` reads into a scratch tracker and copies each stored property onto
  the record already tracked (new ids added, missing ones dropped, file order), under the lock. So a handler holding a
  task across a model call changes the tracked task, the tracker is never empty mid-reload, and an unreadable file
  leaves it untouched. `Drake.ReloadTasksFromFileAsync` first writes a save still in the 2 s debounce (`_savePending`).
  `DrakeFactory.RemoveDrakeAsync` flushes and closes the removed Drake, and `RemoveAllDrakesForProject` closes without
  writing (`CloseWithoutSavingAsync`). A closed Drake refuses every later task-file write. `SyncTaskFromKoboldAsync`
  runs one at a time per task and ignores a repeat of the same terminal state, and `MonitorTasksAsync` leaves a live
  run's finished Kobold to that run. The unused sync `ReloadTasksFromFile` / `ReloadFromFile` were removed.
- **Step-6 split: 8/8 failed** with the old behaviour put back behind the new names (clear-then-load, no pending
  write, no close, no gate, no monitor skip). Fix-dependent: `A_reload_keeps_each_tracked_task_object_and_takes_its_fields_from_the_file`,
  `An_unreadable_task_file_leaves_the_tracker_as_it_was`, `A_change_waiting_in_the_save_debounce_survives_a_reload`,
  `A_split_settled_while_the_area_reloads_narrows_the_original_task` (CR-20),
  `Removing_a_Drake_writes_its_pending_save_and_it_writes_nothing_after`,
  `A_project_reset_closes_its_Drakes_without_writing_their_tasks_back` (CR-21),
  `The_monitor_leaves_a_live_runs_finished_Kobold_to_that_run`,
  `Two_syncs_of_one_finished_Kobold_run_its_verification_once` (CR-22, POSIX shell). No contract pins.
- **Judgement calls.**
  - In-place update rather than refetching by id in each handler. It makes every holder correct at once, so criterion
    2 was rescoped at step 3.
  - A removed Drake refuses later writes rather than writing them. Its successor owns the file, and a late write from
    the old Drake is exactly CR-21. To keep this from dropping a live run's result, the "every unassigned task is
    blocked, unload the Drake" branch in `DrakeExecutionService` now keeps a Drake that has a Working task. (Keeping
    Drakes for blocked areas at all is TASK-287.)
  - A project reset closes without writing, since its task files are being replaced or deleted.
  - The monitor skips only a live run's terminal Kobold; it still syncs Working and Assigned states.
  - A repeated terminal sync returns early rather than re-recording WAL entries, events and breaker counts.
- **Flagged, not fixed.**
  - TASK-315: `PublicAccessTests.With_sign_in_off_on_every_interface_the_server_refuses_requests_and_stops` failed
    once in this run's full suite (1534/1535) and passed 3/3 alone. It is TASK-275's test, not this change.
  - Drake churn for blocked areas stays TASK-287.

## Implementation plan

1. **Reload in place** (`TaskTracker.ReloadFromFileAsync`): read the file into a scratch tracker, then merge under the
   tracker's lock: a record whose id is already tracked has every stored property copied onto the existing object, a
   new id is added, ids no longer in the file are dropped, in the file's order. No moment with an empty tracker, and
   an unreadable file leaves the tracker as it was (it used to be cleared first). `Drake.ReloadTasksFromFile[Async]`
   use it.
2. **No dropped change**: Drake marks a save pending when it queues a debounced save and clears the mark when a write
   starts; a reload with a save pending writes first, then reads.
3. **Removing a Drake closes it**: `DrakeFactory.RemoveDrakeAsync` flushes and closes the removed Drake (its callers in
   `DrakeExecutionService` and `KoboldRunModeHandlers`); `RemoveAllDrakesForProject` (re-analysis, cancel, delete)
   closes them without the final write. A closed Drake refuses every later task-file write with a warning, so a
   handler still running on it cannot write over its successor's file.
4. **One completion at a time per task**: a per-task gate around `SyncTaskFromKoboldAsync`; a second sync that finds
   the task already in the Kobold's terminal state does nothing; `MonitorTasksAsync` leaves a task whose run is live to
   that run's own final sync (which has the worktree path).
5. **Tests** (`TaskReloadTests`): identity kept and fields updated by a reload; CR-20 — a split settled while a reload
   runs during Wyvern's call narrows the original; a debounced change survives a reload; removal flushes, a removed
   Drake writes nothing more, a project reset closes without writing; the monitor leaves a live run's task alone; two
   concurrent syncs of one finished Kobold run its verification once.
6. CLAUDE.md: the Drake bullets on task state.

## Progress log

- step 2 — picked; ranked above TASK-286 because both are silent data loss, but TASK-292 is reached every cycle in normal operation (each reload clears and rebuilds the tracker; removed Drakes are never flushed) while TASK-286's CR-8 needs orphan recovery after a restart; TASK-287/288 stall or loop without losing data; theme key inert (all under STORY-059)
- step 3 — verified: held. CR-20: `ReloadTasksFromFileAsync` runs `_taskTracker.Clear()` then a fresh load, so a handler
  awaiting a model call keeps an object the tracker no longer has, and any change queued in the 2 s debounce is read
  back from the older file. CR-21: `RemoveDrake` only drops the dictionary entries; the save loop keeps running. CR-22:
  `MonitorTasksAsync` syncs every mapped Kobold, so a run whose Kobold already reads Done can be completed by the monitor
  (no worktree path) before `ExecuteTaskAsync`'s own final sync. Rescoped one criterion: "handlers fetch the task again
  by id" is met by the in-place reload itself (a held record stays the tracked record), so no refetch is added.
- step 3b — planned (several files, 6 criteria); plan written above, no grill (unattended)
- step 4 — layer: local
- step 5 — fix in Models/Tasks/TaskTracker.cs, Orchestrators/Drake.cs, Factories/DrakeFactory.cs, Server/Services/DrakeExecutionService.cs, Server/Services/KoboldRunModeHandlers.cs, CLAUDE.md; tests in DraCode.KoboldLair.Tests/Services/TaskReloadTests.cs; suite 1534/1535 (the one failure is TASK-315's flaky test, 3/3 green alone)
- step 6 — reverted fix: 8/8 failed; fix-dependent = all eight TaskReloadTests; contract pins = none
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- spawned TASK-315 (flaky open-access guard test, FIELD-059)
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
