---
id: TASK-316
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-16
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# With one Drake per project, an area holding the slot only for recovery leaves another area's ready work waiting

## Context

Found while fixing TASK-287. `KoboldLair:Limits:MaxParallelDrakes` defaults to 1 (`KoboldLairConfiguration.cs:84`), and
`DrakeExecutionService.EnsureDrakesForProject` creates Drakes in task-file order until `CanCreateDrakeForProject` says
no. An area that needs a Drake only to retry a failed task, hold a parked one or keep a permanently failed task
reported (`HasTasksNeedingADrake`) takes the project's one slot, and an area later in the order with ready tasks gets
no Drake for as long as that lasts: for a permanently failed task whose fix also failed, indefinitely.

This predates TASK-287: creation already gave such an area the slot every cycle and the unload freed it only after the
cycle's creation loop had passed the other areas. TASK-287 made the area keep its Drake between cycles, which keeps the
same outcome.

## Acceptance criteria

- [x] An area with ready tasks gets a Drake within a cycle or two even when another area holds the only slot just to
      wait (failed awaiting retry, parked, given up)
- [x] Failure recovery and decision expiry still reach the waiting area (TASK-287's tests stay green)
- [x] Regression test: two areas, limit 1, the first waiting on a failed task, the second with a ready task

## Out of scope

- Raising the default limit

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

The limit (`KoboldLair:Limits:MaxParallelDrakes`, or the project's `drake.maxParallel`) bounds Drakes **doing work**,
not Drakes that exist. Unloading a waiting Drake instead would bring back TASK-287's stall (recovery and decision
expiry reach only live Drakes), and a working area could then hold the slot over the waiting one forever.

1. `DrakeFactory`: a per-project set of Drakes holding a work slot. `TryHoldWorkSlot(projectId, drakeName)` (true when
   it holds one or one is free, under the factory's lock), `ReleaseWorkSlot(drakeName)`, released also when a Drake is
   removed.
2. `DrakeExecutionService.EnsureDrakesForProject`: an area that is not complete and not fully blocked gets its Drake
   without the count check (the creation rule TASK-287 set; a waiting area needs its Drake).
3. `ProcessDrakeTasksAsync`: a Drake with nothing running and nothing ready releases its slot; a Drake with ready tasks
   starts them only once it holds a slot, else it waits for the next cycle. A Drake with running tasks keeps (or takes)
   its slot.
4. Tests (in the TASK-287 harness): two areas, limit 1, the first waiting on a failed task: the second gets a Drake
   and starts its ready task, and the first keeps its Drake; two areas both with ready work, limit 1: only one starts
   in a cycle; the factory's slot hold, reuse, release and release on removal.

## Outcome

**The fix.** The project's Drake limit (`MaxParallelDrakes`, default 1, or the project's `drake.maxParallel`) was
checked when Drakes were created, in task-file order, so an area that needed its Drake only to wait (a failed task
awaiting retry, a parked task, one given up) took the one slot, and an area with ready work behind it got no Drake,
indefinitely for a permanently failed task. The limit now bounds the Drakes **doing work**: every area that is not
complete and not fully blocked gets its Drake (the waiting one keeps its own, for recovery and decision expiry, as
TASK-287 requires), and a Drake starts ready tasks only once it holds one of the project's work slots
(`DrakeFactory.TryHoldWorkSlot`, under the factory's lock). It frees its slot when it has nothing running and nothing
ready, and on removal. `DrakeFactory.CanCreateDrakeForProject` is gone; nothing else called it.

**Step 6, the mutation proof** (`DrakeWorkSlotTests`, 4 tests), every mutation restored after:
- Creation counting Drakes again: 1/4 failed — `An_area_with_ready_work_starts_while_another_area_only_waits_on_a_failed_task`.
- The slot check ignored (a Drake starts without one): 1/4 — `Two_areas_with_ready_work_start_one_at_a_time_under_a_limit_of_one`.
- A waiting Drake taking the slot instead of freeing it: 1/4 — the ready-area test.
- Removal leaving the slot held: first survived (the count ignores a Drake that no longer exists), so the slot test
  now recreates the removed Drake, which must not inherit the slot; then 1/4 — `A_slot_is_held_once_reused_and_freed_by_release_or_removal`.
- `The_waiting_area_still_gets_its_failed_task_retried` passed under every mutation: a **contract pin, not evidence**
  (criterion 2), as are TASK-287's `BlockedAreaDrakeTests` and `ParkedTaskDrakeTests`, green.

**Judgement calls.**
- Bounding work rather than Drakes, rather than unloading a waiting Drake to make room: an unloaded waiting area is
  reached by neither failure recovery nor the decision-expiry sweep (TASK-287), and a working area could then hold the
  slot over it forever.
- More Drakes may exist than the limit (one per area that needs one). A Drake doing no work holds no Kobold and starts
  nothing; projects have a handful of areas.
- A Drake with a task already running (a restart, orphan recovery) takes a slot if one is free and keeps running if
  not: stopping a run to honour the limit would lose work.
- The three cycle tests start a real run against a refused local port and take about 15 s each (the provider's fixed
  retry policy); one class, run beside the rest of the suite.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked; ranked above TASK-320 because with the default limit of one Drake per project an area holding the slot only to wait stalls another area's ready work, possibly indefinitely (a permanently failed task whose fix failed), where TASK-320's stale specification needs a stop during a specification change; both are wrong results, this one by default configuration
- step 3 — verified: held. `EnsureDrakesForProject` creates in task-file order until `CanCreateDrakeForProject` says no; `HasTasksNeedingADrake` makes a waiting area take the slot, and TASK-287 keeps it between cycles
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Factories/DrakeFactory.cs, DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs; tests in DraCode.KoboldLair.Tests/Services/DrakeWorkSlotTests.cs; 4/4 targeted green, TASK-287's BlockedAreaDrakeTests and ParkedTaskDrakeTests green
- step 6 — mutations: creation counts Drakes 1/4; slot ignored 1/4; waiting Drake holds 1/4; removal keeps slot survived, test tightened, then 1/4; fix-dependent = the ready-area, one-at-a-time and slot tests; contract pins = the retried test, TASK-287's tests; full suite 1618/1618 (built against Birko with its TASK-1098)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
