---
id: TASK-327
parent: STORY-059
feature: null
status: in-progress
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-19
depends-on: []
blocks: []
findings: [CR-27]
spawned-from: TASK-296
pr: null
github-issue: null
jira-key: null
---

# A run's conversation still grows without bound, and a context overflow fails the task as a bad request

> Unblocked 2026-12-22 — Birko TASK-1105 is on Birko's origin/main (db56756a).

## Context

Split from TASK-296 (CR-27) on 2026-12-19. TASK-296 gave the first prompt a budget, and Birko TASK-1100 capped each
tool result, but a long run still sends its whole conversation on every model call, and the provider's 400 for a prompt
over its context window classifies as `LlmFailureKind.BadRequest`, a permanent error, so the task fails. Both live in
Birko's agent loop: filed there as Birko TASK-1105 (FIELD-1096). This task takes that revision into KoboldLair.

## Acceptance criteria

- [ ] Kobold runs set Birko's per-call conversation budget (a value that fits the configured models), and a long run
      keeps running with its first message and every tool call's result intact
- [ ] A context-length rejection reaches `TaskTracker.SetError` as its own kind: not retried unchanged by recovery, and
      named in the task's error
- [ ] Test: a scripted run whose tool results exceed the budget finishes; a scripted context-length failure is
      classified as such

## Out of scope

- The first prompt's budget (TASK-296)
- Summarising older turns with a model call

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-307 because it is the only P1 left and a long run fails outright (a permanent BadRequest on a context overflow) where the P2s degrade output
