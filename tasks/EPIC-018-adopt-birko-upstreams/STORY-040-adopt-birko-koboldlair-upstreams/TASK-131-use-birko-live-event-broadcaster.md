---
id: TASK-131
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

# Use the Birko keyed broadcaster for run events; delete KoboldRunEventSource

## Context

`Services/KoboldRunEventSource.cs` (124) is the generic part; `RunRegistry` stays.

Framework side: Birko TASK-533 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Run events published through the framework broadcaster
- [x] SSE / WebSocket run streams unchanged for clients (RunEventsSseTests green)
- [x] `KoboldRunEventSource` deleted

## Out of scope

- The framework change itself (Birko TASK-533)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

1. Birko first (user's choice, 2026-12-01): Birko TASK-1033 (ad5062f6, by the framework session) gave
   `KeyedEventBroadcaster` a `keyOf` selector with `Publish(event)` and an `Unwatched` hook that adopts a key nobody
   watches at the event that announced it.
2. Red: `KoboldRunEventSourceTests` became `RunEventsTests` (keyed by `RunId`, sequence on the event, drop-oldest gap,
   completion, detach, the unwatched-start hook offered only run starts, delivered as sequence 1, a throwing hook);
   `RunRegistryTests` gained concurrent adoption. Did not compile without `RunEvents`.
3. Green: `Services/RunEvents.cs` over `KeyedEventBroadcaster<Guid, KoboldRunEvent>(keyOf: e => e.RunId)`; its
   `Subscribe(runId, out reader)` hands a mapping `ChannelReader` that sets `LiveEvent.Sequence` on the event, so the
   SSE, WebSocket and registry loops are unchanged. `KoboldRunEventSource` deleted, every reference renamed.
4. `RunRegistry.TrackUnregisteredRuns` adopts under a lock: Birko's hook may be called by each of two racing first
   publishes of a run.

## Notes

- **Built:** `RunEvents` (about 40 lines of DraCode policy: key from the event, the sequence copied onto it for the
  wire's `seq`, the run-start hook of TASK-184). The fan-out, locking and drop-oldest buffers are Birko's. Wire frames
  are unchanged.
- **Behaviour changes from Birko:** two concurrent publishers no longer deliver out of sequence (Birko writes under the
  key's lock); a run's entry is forgotten when its last subscriber leaves, so nothing leaks for a run never completed.
- **Tests:** 880 / 880 (875 on main; the 6 old source tests replaced by 10, plus 1 registry test). Removing the
  adoption lock fails `A_run_start_offered_from_several_threads_at_once_is_adopted_once` 3 / 3.
- **Human test:** N/A as planned; the transports are covered by `RunEventsSseTests`, `KoboldEndpointProtocolTests`,
  `PipelineRunsTests` and `RunsEndpointsTests`, all green.
- Birko ad5062f6 was committed but not yet pushed when this closed; DraCode builds against the local Birko tree.
