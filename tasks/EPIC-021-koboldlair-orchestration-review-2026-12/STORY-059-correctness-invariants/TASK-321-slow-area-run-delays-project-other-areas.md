---
id: TASK-321
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A slow run in one area still delays the next tasks of its project's other areas

## Context

Spawned from TASK-290. A cycle now starts each project's work and does not wait for it, so projects no longer wait on
each other; but a project whose work from an earlier cycle is still going is skipped. That work
(`DrakeExecutionService.ProcessProjectAsync`) awaits every Drake's runs, so a task that becomes ready in area B waits
for area A's slowest run of the same project to end.

The project is the unit on purpose: within it, a Drake's reload (`Drake.ReloadTasksFromFileAsync`) recovers as orphans
the Working tasks with no Kobold mapped, and has never run beside that Drake's own runs. Going per area means proving
that reload, orphan recovery and the completion check (`CheckProjectCompletionAsync`, which removes Drakes) are safe
beside a live run of the same Drake, or keeping each Drake's work whole while areas go on independently.

## Acceptance criteria

- [x] A ready task in one area starts within a cycle while another area of the same project has a run going
- [x] A Drake never reloads or recovers orphans beside its own run, or that is shown safe by a test
- [x] The project's completion check never removes a Drake with a run going

## Out of scope

- Across projects (TASK-290)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

Keep each Drake's work whole while the areas go on independently (the second option the context names):

1. `DrakeExecutionService.ProcessProjectAsync` creates the Drakes, starts each area's work through `ProjectWork` keyed by
   the Drake's name, runs the completion check and returns; it no longer awaits the areas' runs. A Drake whose work is
   still going is not started again, so its reload and orphan recovery never run beside its own runs.
2. The throttle (`MaxConcurrentProjects`) moves from the project's work to each area's work.
3. `CheckProjectCompletionAsync` never removes a Drake whose work is going, and leaves the project's status alone
   while any of its areas is at work (a task's Done reaches the file before its commit lands).
4. `ProcessDrakeTasksAsync` overridable for tests. Tests: two areas, one area's work held: the other's runs again
   next cycle, the held one is not started twice; a held Drake whose tasks all read done is not removed.

## Outcome

**The fix.** A project's work (`DrakeExecutionService.ProcessProjectAsync`) awaited every area's runs, and a cycle skips
a project still at work (TASK-290), so a task ready in one area waited for another area's slowest run. Each Drake's work
is kept whole (its reload, orphan recovery and runs, `ProcessDrakeTasksAsync`) and now goes on by itself: the project's
work creates the Drakes, starts each area's work through `ProjectWork` keyed by the Drake's name, runs the completion
check and returns. An area still at work is not started again, so a Drake's reload never runs beside its own runs. The
completion check skips a Drake at work and leaves the project's status alone while any of its areas works (a task's Done
reaches the file before its commit lands). The throttle (`MaxConcurrentProjects`, 5) moved from the project to the area,
bounding the areas at work at once across projects. `ProjectWork.WhenIdleAsync` now waits until no work is left
running, work started meanwhile included: a project's work starts its areas', which a single snapshot missed (shutdown
too).

**Step 6, the mutation proof** (`AreaWorkTests`, 4 tests), every mutation restored after:
- The project awaiting its areas again: 1/4 failed — `An_area_runs_again_while_another_area_of_the_project_is_still_at_work`.
- An area started again while at work: 4/4.
- A Drake at work removed: 1/4 — `A_Drake_still_at_work_is_not_removed_though_its_tasks_read_done_and_the_project_waits_for_it`.
- The project finished while an area works: 1/4 — the same test.
- `WhenIdleAsync` on one snapshot: first survived (the areas started before the wait began); the test now holds the
  project's work until the wait has begun, then 1/4 — `Waiting_for_the_work_includes_area_work_started_after_the_wait_began`.
- `Shutdown_waits_for_an_areas_work_started_by_its_project` failed only under the restart mutation: close to a pin.
  `ExecutionCycleTests`, `BlockedAreaDrakeTests`, `ParkedTaskDrakeTests`, `DrakeWorkSlotTests` and `AnalysisCycleTests`
  green on the change.

**Judgement calls.**
- Each Drake's work stays whole rather than proving reload and orphan recovery safe beside a live run: the context's
  second option, which needs no new locking in Drake.
- The throttle now counts areas, not projects. With the default limits (one Drake at work per project, TASK-316) that is
  close to the old bound on runs; an area only waiting holds a throttle slot for a moment.
- The project's completion is checked a cycle later than before when its last area just finished: the check runs right
  after the areas start, and waits while any is at work.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked (the user, 2026-12-18); the remaining P3 defect with the widest reach: on the default path one area's long run holds a ready task in another area of the same project
- step 3 — verified: held. `ProcessProjectAsync` awaits every Drake's `ProcessDrakeTasksAsync` (`Task.WhenAll`), and the cycle skips a project whose work is still going (TASK-290)
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (three criteria, design choice named in the context)
- step 4 — layer: local
- step 5 — fix in Server/Services/DrakeExecutionService.cs, Server/Services/ProjectWork.cs; tests in DraCode.KoboldLair.Tests/Services/AreaWorkTests.cs; 4/4 targeted green, the cycle and Drake service suites green
- step 6 — mutations: project awaits areas 1/4; area restarted 4/4; busy Drake removed 1/4; project done early 1/4; WhenIdle snapshot survived, test made deterministic, then 1/4; fix-dependent = all four; contract pins = the shutdown test, close to one; full suite 1663/1663
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
