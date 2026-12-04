---
id: TASK-252
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-04
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The web client chats with Dragon when the server's sign-in is off

## Context

Found 2026-12-04 during TASK-124's human test under AppHost. The server runs with `Authentication:Jwt:Enabled` false,
its default. The web client's screens open, since the route guard follows `/api/config`'s `authRequired` (TASK-113).
The Dragon dock does not: `DragonConnection.follow` (`services/dragon-connection.ts`) sets phase `signed-out` whenever
the browser holds no token, so the chat box stays disabled.

With sign-in off there is no way to get a token, so a local run cannot chat with Dragon from the browser at all. The
`/dragon` socket itself accepts the connection: a socket through the client host's proxy chatted normally.

The home page's "Sign in to see your projects." has the same cause: the projects API is mapped only with sign-in on.
That is out of scope here, but should be noted in the decision.

## Acceptance criteria

- [ ] With `authRequired` false, the dock connects without a token, and the home and project conversations work
- [ ] With `authRequired` true, a signed-out browser still sees the sign-in prompt in the dock, as now
- [ ] A Playwright spec covers both against a throwaway host (sign-in off and on)

## Out of scope

- Listing projects with sign-in off (the REST API is mapped only with sign-in on)

## Human test plan

- [ ] Run AppHost with the default settings, open the client, send Dragon a message from the dock

## Implementation plan

_Populated by `/tasks plan TASK-252` — leave empty until then._
