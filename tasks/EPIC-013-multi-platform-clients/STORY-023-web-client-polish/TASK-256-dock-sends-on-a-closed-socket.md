---
id: TASK-256
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

**Cause (corrected 2026-12-08).** The 2026-12-07 note said the server closed the socket without the `error`. It does
not: a new session, and a resumed one whose agents were never created, both send `error` (`errorType:
configuration`, "Dragon could not start: …") and then close. The client was at fault twice over:
- it reconnected in a loop, showing "reconnecting…" while the reason went unseen;
- a reconnect's resume timer (1.5 s) settled after the socket had closed again and sent on it ("WebSocket is not
  open").

## Acceptance criteria

- [x] The dock sends nothing while its socket is not open: a resume settling while disconnected waits for the next open
      (a Playwright spec with a socket that closes, and no uncaught exception)
- [x] When Dragon cannot start for a session (no provider), the person is told why, the way the error message already
      says it, rather than only "reconnecting…"
- [x] Find out why this server closed the socket while the compose one sent the error (daemon vs. normal start, or the
      session's resume path), and fix the server side if it is the cause

## Out of scope

- Configuring a provider from the dock

## Human test plan

- [x] On a throwaway server with no provider, open the client: the dock says Dragon cannot start and why, and the
      console shows no exception

## Implementation plan

1. `dragon-connection.ts`:
   - an `error` of type `configuration` calls `unavailable(reason)`, which stops the client (`disconnect`), clears any
     resume, and sets the new phase `unavailable` with the reason as the dock's status line;
   - following a project again connects afresh;
   - the `_close` handler clears a pending resume;
   - `sendSelect` and `sendReady` send only on an open socket.
2. `dragon-dock.ts`: the phase reads "not started", with the placeholder "Dragon cannot start".
3. The server needed no change; see the cause above.

## Notes

- 2026-12-08: `dragon-cannot-start.spec.ts` (2), both failing against the old client. Playwright 217/217.
- The human test was the live run of 2026-12-07, where the bug was seen. The spec fakes the server's exact messages
  from that run's log.
