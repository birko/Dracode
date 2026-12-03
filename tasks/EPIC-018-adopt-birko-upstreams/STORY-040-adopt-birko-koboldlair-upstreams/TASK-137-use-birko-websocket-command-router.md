---
id: TASK-137
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use the Birko command router for Dragon commands; keep the handlers

## Context

`Services/WebSocketCommandHandler.cs` (161) + `Models/WebSocket/WebSocketCommand.cs` (11). Its error path drops the request id, so a correlating client waits out its timeout.

Framework side: Birko TASK-539 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Command handlers registered on the framework router
- [x] Local router and command model deleted
- [x] Error replies carry the request id (pairs with TASK-116 on the client)

## Out of scope

- The framework change itself (Birko TASK-539)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-03: **expose only what is safe, and keep what broke findable.**
- A handler's expected errors (project not found, missing data, wrong state) become `WebSocketCommandException` and
  reach the client as written.
- Anything unexpected reaches the client only as "Command 'x' failed unexpectedly (error ref XXXXXXXX); the server log
  has the details." The server logs the full exception under the same reference.
- Birko's router hides an unexpected exception's text by default, since it may carry paths or SQL. The reference is
  DraCode's own wrapper around each handler, so nothing new was needed from Birko.

## Notes

- **Done 2026-12-03.**
  - `WebSocketCommandHandler` maps the 24 commands on Birko's `WebSocketCommandRouter`, with `CommandField = "command"`:
    the web client's `ApiClient` sends `{ type: "command", id, command, data }`.
  - A JSON `"data": null` is passed to the handlers as no data, as they expect.
  - The local dispatch, its reply writers and `WebSocketCommand` are deleted.
  - The handlers' `ArgumentNullException(data)` became "This command needs data.", and their `InvalidOperationException`s
    became `WebSocketCommandException`: 29 in all.
- **Found and fixed:** `cancel_dragon_request` never cancelled anything.
  - `Program.cs` registered a second `DragonRequestQueue`, which only this handler read. Dragon's requests run in
    `DragonService`'s own queue, so the cancel looked in an always-empty queue and answered "No active request found".
  - The handler now uses `DragonService.RequestQueue`, and the second queue is gone (noted at TASK-249).
- **Tests.**
  - `WyvernCommandTests` (6), on a real host:
    - a command is answered with its id;
    - an unknown command, an unknown project and missing data each answer with the id and say what is wrong;
    - an unexpected error (data that is not an object) gives only an 8-hex reference, and the captured log holds the
      exception under it;
    - `cancel_dragon_request` drops a waiting request in Dragon's real queue.
  - Mutations, each failing its test: no reference (the router's bare "failed"), the cancel on a second queue (as
    before), an expected error not marked.
  - Full suite 1020/1020; the solution builds.
- **Human test:** N/A, as planned.
