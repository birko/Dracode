---
id: TASK-287
parent: STORY-059
feature: null
status: todo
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

- [ ] An area with a failed task awaiting retry, a task blocked by a failure, or an open decision keeps a Drake (or
      recovery and decision expiry work from the task files without one)
- [ ] Regression test: the scenario above retries api-1 after its backoff
- [ ] A decision with a timeout on a task of such an area expires on time

## Out of scope

- Closing a removed Drake's save loop (TASK-292)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-287` — leave empty until then._
