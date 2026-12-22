---
id: TASK-310
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake.cs is 5,167 lines: split it along its completion, acceptance, escalation, decision and state seams

## Context

`Orchestrators/Drake.cs` holds task completion, the acceptance gate and fix tasks, escalation routing, decision
parking, scheduling, task state (tracker, WAL, debounced save, reload) and worktrees. Four partial files
(`Drake.Hold.cs`, `.Refinement.cs`, `.Reassignment.cs`, `.Proposals.cs`) split the text, not the state: every part
still reaches every field. Several findings of this review are the same step done differently in two places
(TASK-286, TASK-292).

Seams the review named:

1. `TaskCompletionPipeline`: `SyncTaskFromKoboldAsync`, verification, handoff note, commit; used by the live run,
   orphan recovery and WAL replay alike.
2. `AcceptanceGate`: `PassesAcceptanceAsync`, the checkers, reopen and review, fix tasks and their caps.
3. `EscalationRouter`: `HandleEscalationAsync`, the settle, hold, refinement, reassignment and proposals.
4. `DecisionParking`: park, reconcile, expire, resolve, `AskHumanAsync`, overturns, answers on resume.
5. `TaskScheduler`: ready tasks, dependency resolution (the cross-area loads duplicated in
   `DrakeExecutionService`), the priority sort.
6. `TaskStateStore`: tracker, WAL, save and reload behind one lock; and a `WorktreeManager`.

## Acceptance criteria

- [ ] At least seams 1 and 6 are classes of their own with their own tests; `Drake` delegates to them
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] The remaining seams are either done or filed as their own tasks with the order to take them in
- [ ] CLAUDE.md names the new classes where it names `Drake` methods that moved

## Out of scope

- Fixing the defects the seams expose: those are TASK-286, TASK-288 and TASK-292, best done first or alongside

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-310` — leave empty until then._

## Progress log

- step 2 — picked; the only task left in the pool (P2, refactor)
