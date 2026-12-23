---
id: TASK-338
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-337]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake decision parking: park, reconcile, expire, resolve and ask in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`ParkTaskAsync`, `ReconcilePendingDecisionsAsync`, `ExpirePendingDecisionsAsync`, `ResolvePendingDecisionAsync`,
`AskHumanAsync`, `ApplyOverturnAsync` and its plan revision, `LoadHumanAnswersAsync`, `UnparkAsync` and the decision
callbacks. The escalation router (TASK-339) parks through it.

## Acceptance criteria

- [ ] A `DecisionParking` class owns parking a task on a decision, reconciling with the store, expiry, resolution,
      `ask_human` and overturns, with its own tests; `Drake` delegates to it
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-339 because TASK-339–341 each depend on the seam before them (TASK-337 is merged), and this one is next
