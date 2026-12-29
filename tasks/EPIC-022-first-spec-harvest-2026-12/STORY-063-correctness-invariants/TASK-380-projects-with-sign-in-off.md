---
id: TASK-380
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
blocked: "waiting on a decision by the person: serve the projects to a local run with sign-in off, or say plainly that they need sign-in"
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-15]
pr: null
github-issue: null
jira-key: null
---

# With sign-in off, the web client shows no projects

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

**Needs a decision first:** serve the projects to a local run with sign-in off, or say plainly that they need sign-in.

- **SH-15 (P2).** With sign-in not required, the homepage and project workspace still ask the person to sign in.
  - Where: `DraCode.KoboldLair.Client/src/views/home-view.ts:246`
  - When: Opening the web client on a default local run (sign-in off): no projects can be seen, although Dragon can create them.
  - Fix: Needs a decision: serve /api/v1 to a local principal when sign-in is off, or say plainly that projects need sign-in and drop the misleading link.

## Acceptance criteria

- [ ] SH-15 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-380` — leave empty until then._
