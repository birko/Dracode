---
id: TASK-340
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-339]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake task scheduler: ready tasks, dependency resolution and the priority sort in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`GetUnassignedTasks` and its helpers (`GetComplexityScore`, `ParseDependenciesFromDescription`,
`LoadDoneTasksFromProject`, `LoadFailedTasksFromProject`, `LoadTasksFromOtherAreas`, `HasReadyTasks`). The cross-area
loads are duplicated in `DrakeExecutionService`; one copy should serve both.

**Rescoped on re-verification (2026-12-23):** the class is `ReadyTaskScheduler`, not `TaskScheduler`. It must be public
for `DrakeExecutionService` (another assembly) to share its loads, and a public `TaskScheduler` in
`DraCode.KoboldLair.Orchestrators` would make `TaskScheduler.Default` ambiguous in every file that imports the namespace
alongside `System.Threading.Tasks` (three files call it today). The duplication holds as written, with one difference
between the copies: the service's stopped at the first unreadable task file, so the done tasks of the areas listed after
it were never read, and an area waiting on them was skipped as fully blocked; Drake's skips that file and reads the rest.

## Acceptance criteria

- [x] A `TaskScheduler` class (named `ReadyTaskScheduler`, see Context) owns which tasks are ready, dependency resolution across areas and the priority order,
      with its own tests; `Drake` and `DrakeExecutionService` use the same cross-area loads
- [x] No behaviour change: the existing suite passes unchanged
- [x] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Outcome

Which of a Drake's tasks are ready now lives in `Orchestrators/ReadyTaskScheduler.cs`. That covers ready tasks, cross-area
dependencies, blocking on a failed dependency and unblocking, and the start order. It is built over its Drake like the
other seams. Moved verbatim: `GetUnassignedTasks`, `SortTasksByPriority`, `GetComplexityScore`,
`ParseDependenciesFromDescription` (now public) and `HasReadyTasks`. Drake keeps one-line wrappers for the public ones,
`ParseDependenciesFromDescription` and `LoadTasksFromOtherAreas`, so the other seams' callers are unchanged. Its
`ReopenFixedTasks` / `FixImpact` wrappers, which only the moved sort used, were removed; the scheduler calls
`_drake._gate` directly. No Drake member had to be widened: the ones it reads were already internal.

The three cross-area loads (done texts, failed texts, every task of the other areas) became two static methods:
`TasksOfOtherAreas(taskDir, ownFile, …)` and `OtherAreaTaskTexts(taskFilePath, status, …)`. `DrakeExecutionService`'s
`LoadDoneTasksFromProjectPath` calls the second, and its `IsAreaFullyBlocked` parses dependencies with
`ParseDependenciesFromDescription` instead of its own copy of the regex (same results: no clause and an empty clause are
both "ready"). The folders read are unchanged: `LoadTasksFromOtherAreas` reads the task file's own folder, and the
done/failed loads read `<project>/tasks`, as before.

**Behaviour:** the existing suite passed unchanged (1849/1849) with the move alone. One change was deliberate: the
service's copy stopped at the first unreadable task file. It now skips that file and reads the rest, as Drake always did.

**Tests:** `ReadyTaskSchedulerTests` (12) and one in `BlockedAreaDrakeTests`, which reaches the service's check through
`IsAreaFullyBlocked`, now internal. Full suite 1862/1862; the solution builds.

**Proved the guards can fail:** 14 mutations, each failing 1–3 tests (of 164 filtered, 21 for the last three):
- caught only by the new tests (8): other areas' done tasks ignored, other areas' failed tasks ignored, the complexity
  order dropped, an unreadable area aborting the load, the dependency clause not parsed, the service reading failed tasks
  as done, the service ignoring dependencies, and the service's old abort-on-unreadable copy;
- also caught by existing tests (6): no block on a failed dependency (`FixTaskTests`), never unblocking (`FixTaskTests`),
  structured dependencies ignored (`ParkedTaskDrakeTests`), priority ignored (`FixTaskTests`), the agent type not
  normalised (`DrakeWorkSlotTests`), and the own file not skipped (`FixTaskTests`).

The two service mutations survived the first run, because nothing tested `IsAreaFullyBlocked`. The `BlockedAreaDrakeTests`
case was added for them.

**Judgement calls:**
- Unifying the two copies meant choosing one failure rule. The per-file skip won: the stricter abort hid healthy areas'
  done tasks behind one bad file, and the project already reports an unreadable file through
  `ProjectTaskCount.Unreadable`.
- A failure to list the folder still throws out of Drake's load, as before. The service still catches it and reads it as
  no done tasks.
- Flagged, not fixed: none.

## Progress log

- step 2 — picked; ranked above TASK-341 because TASK-341 depends on it (the last of the five CR-42 seams, taken in the order TASK-310 set); the only other todo tasks in the pool
- step 3 — verified: rescoped: the name (`ReadyTaskScheduler`, a public `TaskScheduler` clashes with System.Threading.Tasks); the duplication holds, with the service's copy aborting at an unreadable file
- step 3b — not planned as a separate draft: three files, the moves named by the task; worked from its Context and the seam pattern of TASK-337–339
- step 4 — layer: local
- step 5 — fix in ReadyTaskScheduler.cs, Drake.cs, DrakeExecutionService.cs; tests in ReadyTaskSchedulerTests.cs, BlockedAreaDrakeTests.cs; existing suite 1849/1849 with the move alone, full suite 1862/1862
- step 6 — 14 mutations, each failed 1–3 tests; fix-dependent = the new scheduler tests and the blocked-area case; contract pins = FixTaskTests, ParkedTaskDrakeTests, DrakeWorkSlotTests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
