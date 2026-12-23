---
id: TASK-339
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: [TASK-338]
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake escalation router: the settle, hold, refinement, reassignment and proposals of an escalation in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`HandleEscalationAsync`, `SettleEscalationAsync`, `TryRouteToHumanAsync`, `RunAutomaticRouteAsync` and the partial
files `Drake.Hold.cs`, `Drake.Refinement.cs`, `Drake.Reassignment.cs`, `Drake.Proposals.cs` and `Drake.Attempts.cs`,
which split the text and not the state.

## Acceptance criteria

- [ ] An `EscalationRouter` class owns the route of an escalation (hold, revise, refine, reassign, propose, the
      attempt budget), with its own tests; the partial files' code moves into it or beside it
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-340 because TASK-340–341 each depend on the seam before them (TASK-338 is merged), and this one is next
