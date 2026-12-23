---
id: TASK-340
parent: STORY-061
feature: null
status: in-progress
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

## Acceptance criteria

- [ ] A `TaskScheduler` class owns which tasks are ready, dependency resolution across areas and the priority order,
      with its own tests; `Drake` and `DrakeExecutionService` use the same cross-area loads
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-341 because TASK-341 depends on it (the last of the five CR-42 seams, taken in the order TASK-310 set); the only other todo tasks in the pool
