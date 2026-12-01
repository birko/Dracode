---
id: TASK-138
parent: STORY-040
feature: null
status: done
priority: P3
assignee: ai
created: 2026-10-08
depends-on: [TASK-131]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Stream run events with the Birko SSE result

## Context

`Api/RunsEndpoints.cs` L134–194 (`StreamRunEventsAsync`, `WriteFrameAsync`).

Framework side: Birko TASK-540 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Endpoint returns the framework result
- [x] Local frame writer deleted
- [x] `RunEventsSseTests` green; TASK-107 (nginx check) still applies

## Out of scope

- The framework change itself (Birko TASK-540)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

1. First, two tests pinning what the refactor could break, both green on the old loop: each frame's `id:` is the
   run's sequence (1, 2, 3), and a run whose start fails while watched (`RunRegistry.Fail`, no terminal event, the
   stream only completed) gets its ending from the registry and the stream closes.
2. Import `Birko.Communication.SSE.AspNetCore` (Birko TASK-540) in the server.
3. `GET /api/v1/runs/{id}/events` returns `SseResults.Stream`: subscribed before returning, `owns` the subscription,
   heartbeat `SseHeartbeat`, terminal on `kobold_complete` / `error`. Each frame is an `SseEvent` (`id` = seq, `event` =
   type, `data` = the wire JSON), so the frame text has Birko's one producer.
4. DraCode keeps `RunFramesAsync`, the frame source: the run's wire frames, and the registry's ending for a run that
   ended before the subscription or without a terminal event (rechecked every `SseHeartbeat`, and 50 ms after the
   stream completes, as before). `StreamRunEventsAsync`'s loop and `WriteFrameAsync` deleted.

## Notes

- **Built:** the endpoint is about 20 lines over Birko's result; headers (`text/event-stream`, `no-cache`,
  `X-Accel-Buffering: no`, response buffering off), heartbeat, terminal stop and disconnect are Birko's. Frames are
  byte-for-byte as before. TASK-107 (the nginx check) still applies and now checks Birko's headers.
- **Tests:** 882 / 882 (2 new in `RunEventsSseTests`, 7 there). Removing the registry fallback fails both ending tests
  (the run that had ended, the start that failed).
- **Human test:** N/A as planned; `RunEventsSseTests` drives the real endpoint over `WebApplicationFactory` with
  `?token=` auth, frames, heartbeat and disconnect.
