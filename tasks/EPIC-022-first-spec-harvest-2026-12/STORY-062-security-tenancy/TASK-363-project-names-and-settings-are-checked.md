---
id: TASK-363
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
findings: [SH-33, SH-60, SH-98]
pr: 283
github-issue: null
jira-key: null
---

# Project names, workspace paths and full settings updates are checked

## Context

Found by the first spec harvest; confirmed on `main` at c3f49a19 before the fix. Details: the report, by finding id.

## Acceptance criteria

- [x] A name that is not a folder of its own is refused on every way to create a project
- [x] The workspace view stays inside the workspace and does not open links
- [x] A full settings update is validated before anything is saved

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-363` — leave empty until then._
