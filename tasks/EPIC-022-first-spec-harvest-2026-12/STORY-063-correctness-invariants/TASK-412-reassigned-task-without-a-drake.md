---
id: TASK-412
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2027-01-01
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

# A task reassigned in an area with no Drake shows its old state

## Context

Left open by TASK-398.

- **What happens:** `batch_task_operations` `reassign` on a task no Drake holds changes the area's task file only. Its row in the task store keeps the old status, agent and error, so the REST views and the Board show them until a Drake next loads the area.
- **Where:** `DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs`, `ReassignTaskAsync` (the loop after "An area no Drake holds"). It uses a `TaskTracker` without a `Repository`.
- **Also there:** the plan is not rendered afterwards, and a finished project is not reopened, as a retry does.
- **Fix:** move the change into `DrakeFactory`, beside `RetryFailedTaskAsync` and `SetTaskPriorityAsync`, which change the file and the store together. Decide whether reassigning a failed task in a finished project reopens it as a retry does.

## Acceptance criteria

- [ ] A task reassigned in an area with no Drake reads Unassigned, with its new agent and no error, in the task store at once
- [ ] The rendered plan follows the change
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Reassigning a task a Drake holds (TASK-378)

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-412` — leave empty until then._
