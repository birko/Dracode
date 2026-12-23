---
id: TASK-337
parent: STORY-061
feature: null
status: in-progress
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-42]
pr: null
github-issue: null
jira-key: null
---

# Drake acceptance gate: the acceptance check, its checkers, reopen, review and fix tasks in a class of their own

## Context

Filed by TASK-310, which took the first two seams the review named for `Drake.cs` (CR-42): `TaskStateStore` (task
state) and `TaskCompletionPipeline` (a finished run to Done), each a class with its own tests. Following them, the class
is built over the Drake and reads its state through it; the fields it reads were widened from private to internal.
Take the remaining seams in this order: TASK-337, TASK-338, TASK-339, TASK-340, TASK-341.

`PassesAcceptanceAsync`, `WithCheckersAsync`, `ParkForReviewAsync`, `ReopenOrEscalateAsync`, `EscalateAcceptanceAsync`,
`FailAcceptanceAsync`, `ApplyReviewAsync`, `FileAdvisoryFindingsAsync`, `FileFixTaskAsync`, `ReopenFixedTasksAsync` and
`FixImpact`. `TaskCompletionPipeline` calls into it, so it comes first: the pipeline then calls a class, not the Drake.

## Acceptance criteria

- [ ] An `AcceptanceGate` class owns the check, the checkers, reopen and review, and the fix tasks with their caps, with
      its own tests; `Drake` and `TaskCompletionPipeline` delegate to it
- [ ] No behaviour change: the existing suite passes unchanged
- [ ] CLAUDE.md names the new class where it names the `Drake` methods that moved

## Out of scope

- The other seams of CR-42 (each its own task)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-338 because TASK-338–341 each depend on the seam before them, and this one is first in that order
