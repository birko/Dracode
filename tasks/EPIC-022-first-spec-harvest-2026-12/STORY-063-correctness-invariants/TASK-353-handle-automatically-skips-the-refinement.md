---
id: TASK-353
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-107]
pr: null
github-issue: null
jira-key: null
---

# "Handle it automatically" does nothing for a split, infeasible or missing-dependency escalation

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-107.** `DraCode.KoboldLair/Orchestrators/EscalationRouter.Refinement.cs:33`.
  DecisionParking.RunAutomaticRouteAsync calls HandleEscalationAsync(alert, AutoResolve) while the task is still
  parked. After asking Wyvern, RefineEscalatedTaskAsync returns 'no change - the task became ... meanwhile' whenever
  IsParked(task.Status), without checking disposition (ReassignEscalatedTaskAsync does check it). The model call is
  spent, nothing changes, and the task is requeued as it was. The existing test for this answer only covers
  WrongAgentType.

## Acceptance criteria

- [ ] The answer, and a decision that timed out, apply Wyvern's refinement to the parked task
- [ ] A task parked on another decision meanwhile is still left alone
- [ ] Tests: each of the three kinds, by answer and by timeout

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-353` — leave empty until then._
