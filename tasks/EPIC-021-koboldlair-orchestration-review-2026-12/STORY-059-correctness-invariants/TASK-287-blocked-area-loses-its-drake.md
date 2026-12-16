---
id: TASK-287
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-11]
pr: null
github-issue: null
jira-key: null
---

# An area whose tasks are all blocked loses its Drake, so its failed task is never retried

## Context

`DrakeExecutionService.ProcessDrakeTasksAsync` (`DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs:300-307`)
removes the Drake when unassigned tasks exist but none is ready ("Unloading Drake to free up resources"), without
asking `HasTasksNeedingADrake` (line 512). `FailureRecoveryJob` (line 113) works only through
`_drakeFactory.GetDrakesByProject`, and so does the expiry of overdue decisions.

Scenario: api-1 fails with a transient error, api-2 becomes BlockedByFailure, api-3 waits on api-2. Each cycle the
Drake is created and removed again, so api-1 is never retried, no fix task is filed, and a decision's timeout never
fires. Nothing tells a person. The create-and-remove churn also feeds TASK-292 (a removed Drake is not closed).

## Acceptance criteria

- [x] An area with a failed task awaiting retry, a task blocked by a failure, or an open decision keeps a Drake (or
      recovery and decision expiry work from the task files without one)
- [x] Regression test: the scenario above retries api-1 after its backoff
- [x] A decision with a timeout on a task of such an area expires on time (the Drake that runs the expiry sweep stays;
      the sweep itself is `ExpirePendingDecisionsAsync`'s existing coverage)

## Out of scope

- Closing a removed Drake's save loop (TASK-292)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-287` — leave empty until then._

## Outcome

**The fix.** The Drake cycle removed an area's Drake whenever its unassigned tasks were none of them ready, though
creation had just made that Drake because the area held a failed or parked task. The unload now asks the same rule as
creation (`DrakeExecutionService.MayUnloadIdleDrake` → `HasTasksNeedingADrake`), so the Drake stays for failure
recovery and the decision-expiry sweep, which work only through live Drakes. An area that only waits on another area's
work still unloads.

**Step 6.** With the old rule put back behind the new name (`Unassigned && no Working`), 6 of 8 tests in
`BlockedAreaDrakeTests` failed: `A_failed_task_in_an_area_whose_other_tasks_wait_on_it_is_retried_after_its_backoff`,
`An_area_whose_tasks_wait_on_a_parked_task_keeps_the_Drake_that_expires_its_decision`, and
`A_Drake_is_not_unloaded_while_a_task_needs_it` for Failed, AwaitingHumanDecision, Verify and NotInitialized.
Contract pins, not evidence: `A_Drake_is_not_unloaded_while_a_task_needs_it(Working)` (TASK-292 already guarded it)
and `An_area_whose_tasks_only_wait_on_another_areas_task_may_still_unload_its_Drake`.

**Judgement calls.** Keeping the Drake was chosen over teaching recovery and expiry to work from the task files: the
Drake owns task state (TASK-153), and a second writer of the task file is what TASK-292 just removed. Keeping every
blocked area's Drake loaded was rejected: an area that only waits on another area needs no supervisor.

**Flagged, not fixed.** A permanently failed task keeps its area's Drake loaded for as long as it stays Failed; that
is the rule creation already followed, and the cost is one idle supervisor per such area. With the default of one
Drake per project that supervisor holds the project's only slot, so another area's ready work waits: pre-existing
(creation already gave it the slot every cycle), filed as TASK-316.

## Progress log

- step 2 — picked; ranked above TASK-288 because both are silent P0s, but this one is fixable in one place with no open design question (key 4), while TASK-288 needs a limit and a card designed across three loops
- step 3 — verified: held. Creation (`EnsureDrakesForProject` → `IsAreaFullyBlocked`) already keeps a Drake for an area with a Failed, parked or running task (`HasTasksNeedingADrake`), but `ProcessDrakeTasksAsync` removes it in the same cycle when no unassigned task is ready, asking only `WorkingTasks == 0`; the Drake lives only inside a cycle, so `FailureRecoveryJob` and `DrakeMonitoringService` (both via `GetDrakesByProject`) never see it
- step 3b — not planned: one file, 3 criteria, no feature:, no unknowns
- step 4 — layer: local
- step 5 — fix in DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs; tests in DraCode.KoboldLair.Tests/Services/BlockedAreaDrakeTests.cs; suite 1550/1550 green
- step 6 — reverted fix: 6/8 failed; fix-dependent = retried-after-backoff, parked-keeps-Drake, not-unloaded(Failed, AwaitingHumanDecision, Verify, NotInitialized); contract pins = not-unloaded(Working), cross-area-wait-may-unload
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
