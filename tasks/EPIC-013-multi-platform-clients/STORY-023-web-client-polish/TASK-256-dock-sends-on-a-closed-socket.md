---
id: TASK-256
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-06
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

# The Dragon dock never sends on a closed socket, and says why Dragon cannot start

## Context

Found 2026-12-06 during TASK-023's human test, on a throwaway server with no LLM provider configured.

- **What the server did.** It could not create Dragon's agents ("Could not create the Dragon agents for session …"),
  and the `/dragon` socket closed.
- **The bug.** The dock then threw an uncaught `Error: WebSocket is not open`, over and over:
  `DragonConnection.resumeSettled` → `sendSelect` → `WsClient.send`. The resume timer settles while the socket is down
  and sends anyway.
- **What the person saw.** "reconnecting…" forever. An earlier compose test, against the same kind of server, got a
  clear `error` message ("Dragon could not start: No provider for agent type 'dragon' …"); here the socket closed
  before the person was told.

**Cause found 2026-12-07** (the live test of TASK-255, throwaway daemon). Dragon's agents could not be created ("No
provider for agent type 'dragon': 'zai' is not configured, and neither is the default provider ''"). The server logged
`Could not create the Dragon agents for session …` and closed the socket without sending the `error` message; the
client reconnected, and the same thing happened again. So the server side is `DragonService.HandleWebSocketAsync`: it
must tell the person before it closes (the compose run sent the error because its failure came later). The client's
"WebSocket is not open" exceptions were seen again.

## Acceptance criteria

- [ ] The dock sends nothing while its socket is not open: a resume settling while disconnected waits for the next open
      (a Playwright spec with a socket that closes, and no uncaught exception)
- [ ] When Dragon cannot start for a session (no provider), the person is told why, the way the error message already
      says it, rather than only "reconnecting…"
- [ ] Find out why this server closed the socket while the compose one sent the error (daemon vs. normal start, or the
      session's resume path), and fix the server side if it is the cause

## Out of scope

- Configuring a provider from the dock

## Human test plan

- [ ] On a throwaway server with no provider, open the client: the dock says Dragon cannot start and why, and the
      console shows no exception

## Implementation plan

_Populated by `/tasks plan TASK-256` — leave empty until then._
