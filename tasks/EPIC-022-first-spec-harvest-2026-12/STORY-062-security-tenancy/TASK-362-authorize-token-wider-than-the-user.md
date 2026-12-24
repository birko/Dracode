---
id: TASK-362
parent: STORY-062
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-24
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-348]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# An app signed in through /authorize can get more than the user holds

## Context

Found by the Birko.Framework session while fixing TASK-348 (its TASK-1149). The authorization-code grant narrowed a
token's scope to the client's allowed scopes and the user's consent, not to what the user holds. The framework's fix
reads the `ResolveUserScopes` option DraCode sets since TASK-348; DraCode's half is the changed test call and tests over
its own routes. Done on the local branch `task/TASK-362` (on top of `task/TASK-348`); push it once Birko.Framework
bc9b9f85 is on its public `main`, since it does not compile without it.

## Acceptance criteria

- [x] A token from `/authorize`, and its refresh, never carries a permission the signed-in user does not hold
- [x] A user holding none of what the app asks for gets no code
- [x] Tests for both, over the server's own routes

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-362` — leave empty until then._
