---
id: TASK-364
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
findings: [SH-27, SH-63, SH-231, SH-234, SH-235]
pr: 284
github-issue: null
jira-key: null
---

# Dragon follows the opened project's folders and grants

## Context

Found by the first spec harvest; confirmed on `main` at c3f49a19 before the fix. Details: the report, by finding id.

## Acceptance criteria

- [x] Switching project replaces the allowed paths
- [x] A removed grant applies from the next turn
- [x] Sandbox mode decides whether grants apply to Dragon

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-364` — leave empty until then._
