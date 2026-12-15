---
id: TASK-289
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-15, CR-16]
pr: null
github-issue: null
jira-key: null
---

# A Drake's stuck-Kobold sweep fails other projects' Kobolds, and never stops the stuck run

## Context

- **CR-15.** `KoboldFactory.GetStuckKobolds` (`Factories/KoboldFactory.cs:148`) returns every Working Kobold of the
  server past the timeout. `Drake.HandleStuckKoboldsAsync` (`Drake.cs:2705-2745`) calls it with its own project's
  timeout and marks each result Failed, skipping only tasks parked in this Drake. A project with a short timeout
  therefore fails the Kobolds of a project with a long one.
- **CR-16.** The sweep marks the Kobold Failed but does not call `CancelRun`, so a call that truly hangs keeps
  running, and (TASK-290) keeps the execution cycle waiting.

## Acceptance criteria

- [ ] A Drake's sweep sees only its own tasks' Kobolds
- [ ] A Kobold found stuck has its run cancelled before it is marked Failed
- [ ] Regression test: two projects with different timeouts; the longer one's Kobold is untouched by the other's
      sweep

## Out of scope

- The reasoning monitor's own stall rules

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-289` — leave empty until then._
