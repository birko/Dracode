---
id: TASK-380
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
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

**Decided 2026-12-30:** show the projects locally. With sign-in off the API serves requests made on the server's own machine as the local
user; other machines get nothing. Browser requests are limited to the web client's own address.

- **SH-15 (P2).** With sign-in not required, the homepage and project workspace still ask the person to sign in.
  - Where: `DraCode.KoboldLair.Client/src/views/home-view.ts:246`
  - When: Opening the web client on a default local run (sign-in off): no projects can be seen, although Dragon can create them.
  - Fix: Needs a decision: serve /api/v1 to a local principal when sign-in is off, or say plainly that projects need sign-in and drop the misleading link.

## Acceptance criteria

- [x] SH-15 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

- `LocalAccess` (server, sign-in off, not a daemon): a request from this machine runs as the local user, who owns what the
  local Dragon creates. Another machine, a proxy's caller or an unknown host name stays nobody (401 on `/api/v1`).
- `/api/v1` is mapped with sign-in off too, and so for a daemon's token holder. A JWT counts for nothing there, on a daemon
  or a plain server: only the machine, or the daemon's own token, lets a caller in.
- CORS follows the client's origins with sign-in off as well: `KoboldLair:Network:ClientOrigins`, else loopback pages. A
  browser request or socket from any other page is refused (403), and the client host refuses such a socket for its proxies.
- The web client asks the API without a token when the host says no sign-in is needed, and says why when it gets 401.
