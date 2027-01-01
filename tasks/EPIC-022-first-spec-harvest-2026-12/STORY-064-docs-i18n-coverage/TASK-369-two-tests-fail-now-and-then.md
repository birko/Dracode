---
id: TASK-369
parent: STORY-064
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-24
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

# Two tests on main fail now and then under load

## Context

Seen on 2026-12-24 while running the suite in parallel parts on Windows. Neither test's code was changed by the branches under test. Cause not known.

- `UnreadableProjectFilesTests.Reading_while_the_files_are_saved_sees_one_whole_version_or_another`: read 0 features instead of 1 or 301, once; 32 loaded repeats and a standalone race of the same reads and swaps did not show it again. If it is real, a reader outside the edit gate can see a project's features as empty for a moment (`SpecificationService.ReadText` takes "not found" as "none").
- `TaskRetryTests.With_no_Drake_the_task_is_reset_in_its_file_and_the_store_follows`: the store's row still held the old error after a retry, once. Perhaps the order of the tracker's queued store writes and the direct ones in `DrakeFactory`.
  - 2026-12-29: again in a full run, and once in three runs of its class alone, so it repeats easily. Reading supports the order: `TaskTracker.SyncToRepository` queues one copy per change (the first, `UpdateTask`, still holds the old error) and nothing waits for the queue, so a queued copy can land after the direct write.
- `TaskStateStoreTests.Rapid_queued_saves_make_one_write` (2027-01-01, once in a full run; eight runs of its class alone passed): it found no save after a fixed 800 ms wait for a 200 ms debounce. Probably the wait, too short under load: wait for the save instead.
- `DaemonDiscoveryTests.TryFindLocalDaemon_finds_a_running_daemon_with_its_address_and_token` (2027-01-01, in two full runs in a row; the daemon tests passed alone right after each): the daemon had started, but the test looks for it once, and `TryFindLocalDaemonAsync` gives its one request a short limit (`ProbeTimeout`), likely too short with eight test parts running. Look again until a deadline, as `SpawnLocalDaemonAsync` does.

## Acceptance criteria

- [ ] The cause of each is known: a defect of the code, fixed, or of the test

## Out of scope

- None

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-369` — leave empty until then._
