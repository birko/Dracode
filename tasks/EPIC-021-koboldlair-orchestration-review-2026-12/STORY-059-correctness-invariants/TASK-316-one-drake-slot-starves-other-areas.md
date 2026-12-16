---
id: TASK-316
parent: STORY-059
feature: null
status: todo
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

- [ ] An area with ready tasks gets a Drake within a cycle or two even when another area holds the only slot just to
      wait (failed awaiting retry, parked, given up)
- [ ] Failure recovery and decision expiry still reach the waiting area (TASK-287's tests stay green)
- [ ] Regression test: two areas, limit 1, the first waiting on a failed task, the second with a ready task

## Out of scope

- Raising the default limit

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-316` — leave empty until then._
