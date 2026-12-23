---
id: TASK-361
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: 278
github-issue: null
jira-key: null
---

# Dragon's chat lets a caller who may only look change projects

## Context

Found while fixing TASK-360, by reading the code; not reproduced by running it. `/dragon` requires a signed-in caller and
nothing more, and `DragonSession.IsAdmin` is true for `view_all`. So the `viewer` role reaches every project, and a caller
with only `view_own` their own, with every council tool: cancel, reset, delete, approve, merge, retry. REST and `/wyvern`
(TASK-344) take `manage_projects` or `execute_agents` for the same changes.

`TurnReceipt` already classifies every council tool and action as a change or a read; the check could use its table.

Found on the way and fixed with it: the socket's `reload` message set the whole server's Dragon provider for any caller
(missed by TASK-344), and `answer_decision` checked no permission.

## Acceptance criteria

- [x] A council tool that changes something needs the permission its REST counterpart needs; reading needs none
- [x] With sign-in off, the local user keeps every tool
- [x] Tests: owner, viewer, a caller with `view_own` only, admin

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-361` — leave empty until then._
