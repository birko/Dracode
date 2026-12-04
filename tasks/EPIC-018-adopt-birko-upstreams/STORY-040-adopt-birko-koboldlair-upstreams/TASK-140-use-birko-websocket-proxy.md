---
id: TASK-140
parent: STORY-040
feature: null
status: done
priority: P3
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Proxy /dragon and /wyvern in the client host with the Birko WebSocket proxy

> **Unblocked 2026-10-14:** Birko TASK-542 (the WebSocket reverse proxy, `MapWebSocketProxy`) is done; the blocker was stale. Subprotocol forwarding is still open as Birko TASK-569.

## Context

`DraCode.KoboldLair.Client/Program.cs` (190): two duplicated proxy handlers + `RelayWebSocketAsync`. The security defects are fixed first in TASK-119.

Framework side: Birko TASK-542 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Both routes mapped with the framework proxy
- [x] Local relay code deleted
- [x] Certificate validation stays on

## Out of scope

- The framework change itself (Birko TASK-542)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

- **Proxy.** Both routes use Birko's `MapWebSocketProxy`.
- **Token.** The caller's own `?token=` goes upstream as Birko's QueryString credential; the server reads a socket's token
  from `?token=`.
- **Session id.** Decided with the user 2026-12-03: ask Birko to forward named query parameters rather than keep
  DraCode's `/dragon` relay. Birko TASK-1061 added `WebSocketProxyOptions.ForwardQueryParameters` (commit 87823e4c).
  It refuses a name equal to the credential parameter, so a client cannot smuggle a second token.

## Notes

- **Done 2026-12-04.**
  - `DraCode.KoboldLair.Client/ServerSocketProxies.cs` maps `/dragon` and `/wyvern`. Its settings: `Credential` is the
    caller's token, sent upstream as a query parameter; `ForwardQueryParameters` is `{ sessionId }`;
    `DangerousAcceptAnyServerCertificate` is on only with the Development opt-out, as before.
  - `ServerWebSocketProxy.cs` (the local relay) and its tests are deleted.
  - The client host imports only Birko.Communication, Birko.Security and Birko.Communication.WebSocket.
  - Gained from Birko: sub-protocols are forwarded (TASK-569), the upstream is connected before the browser is accepted
    (502 when it cannot be), and the buffer is 16 KB where it was 4 KB.
- **Tests.** `ServerSocketProxiesTests` (13), over real Kestrel hosts:
  - the token and session id arrive escaped, and no other query parameter does;
  - no token when the caller has none;
  - messages and a browser close relay on both paths;
  - a server close (4001, "token expired") reaches the browser;
  - a request that is not a socket gets a 400;
  - a self-signed upstream is refused and never reached;
  - the certificate opt-out holds only in Development.
  - Mutations, 6, each killed: no session id forwarded, the token sent as a header, a further parameter forwarded,
    `/wyvern` unmapped, the opt-out ignoring the environment, any certificate accepted.
  - Full suite 1039/1039; the solution and the client host build.
- **Human test.** N/A, as planned: covered end to end over real hosts.
