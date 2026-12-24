---
id: TASK-365
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-24
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-146, SH-148, SH-149, SH-150]
pr: 285
github-issue: null
jira-key: null
---

# Service keys: ownership, names and revocation

## Context

Found by the first spec harvest; confirmed on `main` at c3f49a19 before the fix. Details: the report, by finding id.

## Acceptance criteria

- [x] A key cannot create keys; revoking one revokes those it created
- [x] Revoking another person's key takes manage_users
- [x] A key whose owner was not recorded is removed
- [x] A taken name is refused at /register

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-365` — leave empty until then._
