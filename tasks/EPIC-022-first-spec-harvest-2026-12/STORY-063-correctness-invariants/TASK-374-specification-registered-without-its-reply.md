---
id: TASK-374
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-21]
pr: null
github-issue: null
jira-key: null
---

# A specification written in a reply nobody received never becomes a project

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-21 (P1).** A specification written in a reply that is not delivered is never registered as a project.
  - Where: `DraCode.KoboldLair.Server/Services/DragonRequestQueue.cs:636`
  - When: The page is reloaded or closed, or the reply times out or fails, in the turn in which Sage writes a new project's specification.
  - Fix: Register the specification when it is written (or at the end of every turn), whatever becomes of the reply.

## Acceptance criteria

- [ ] SH-21 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-374` — leave empty until then._
