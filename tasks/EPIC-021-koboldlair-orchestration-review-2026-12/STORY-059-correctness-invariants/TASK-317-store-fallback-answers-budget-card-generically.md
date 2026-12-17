---
id: TASK-317
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-17
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A budget card answered with no Drake holding its task reruns it without clearing its count

## Context

Spawned from TASK-288. A task that used its automatic attempts waits on a budget card (`Drake.IsAttemptBudgetCard`), and
its Drake answers it (`Drake.AnswerAttemptBudgetAsync`): instructions clear `AutomaticAttempts` and rerun it, "Handle it
automatically" fails it for good. When no Drake holds the task, `DrakeFactory`'s store fallback answers the decision
generically: it reopens the task in its file without clearing the count (so the next attempt goes straight back to a
card) and reads "Handle it automatically" as an ordinary escalation answer. Since TASK-287 an area with a parked task
keeps its Drake, so this is not reached in practice; a removed or reset Drake could reach it.

## Acceptance criteria

- [ ] The store fallback answers a budget card as its Drake would: instructions clear the count and rerun the task,
      "Handle it automatically" fails it with `ErrorClassifier.AttemptsSpentPrefix`
- [ ] A regression test answers a budget card through the fallback

## Out of scope

- The budget itself (TASK-288)

## Human test plan

N/A — fully covered by automated tests.
