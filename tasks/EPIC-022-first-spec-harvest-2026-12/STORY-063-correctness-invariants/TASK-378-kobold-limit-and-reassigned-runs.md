---
id: TASK-378
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-5, SH-6]
pr: null
github-issue: null
jira-key: null
---

# More Kobolds than the limit, and a reassigned task's old run goes on

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-5 (P2).** The per-project Kobold limit can be exceeded when several ready tasks start together.
  - Where: `DraCode.KoboldLair/Orchestrators/Drake.cs:393`
  - When: Two or more tasks ready in the same cycle in a project at the default Kobold limit of 1: all start together, in the same folder when they have no feature branch.
  - Fix: Reserve the project's place atomically in KoboldFactory at the check, released if no Kobold is made.
- **SH-6 (P2).** Reassigning a running task does not stop its run, which later overwrites the reassignment.
  - Where: `DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs:240`
  - When: Asking Dragon to reassign a task to another agent type while it is running.
  - Fix: Call Drake.TakeTaskFromItsKobolds before changing the task, as cancel and the router's reassignment do.

## Acceptance criteria

- [ ] SH-5 no longer happens
- [ ] SH-6 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-378` — leave empty until then._
