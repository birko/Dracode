---
id: TASK-353
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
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

- [x] The answer, and a decision that timed out, apply Wyvern's refinement to the parked task
- [x] A task parked on another decision meanwhile is still left alone
- [x] Tests: each of the three kinds, by answer and by timeout

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by `TaskRefinementTests` (each kind, by answer and by timeout, and a removal).

## Implementation plan

`RefineEscalatedTaskAsync` refines a task still parked on the decision being settled, and leaves one with another open
decision alone. Three things came with it:

- A removal unparks the task first: a parked task cannot be cancelled.
- While a decision is applied, the reconcile leaves its task alone. It used to start the same route again (harmless only
  because nothing was applied), or to unpark a timed-out task in the middle of it.
- A task is not unparked after its decision is applied while another decision of it is open.
