---
id: FEATURE-020
generated: 2026-06-17
---

# Daemon mode for KoboldLair.Server — Status

> Auto-generated rollup. PM/stocktaker audience, no code jargon.

**Phase:** building

## Decisions at a glance

| State | Count |
|-------|-------|
| ✅ approved | 7 |
| ✏️ changed | 0 |
| ⏸️ deferred | 0 |
| ❌ removed | 0 |
| 💭 proposed (undecided) | 0 |

## Build progress

2 / 3 tasks done.

| Task | Status |
|------|--------|
| Background daemon with start / stop / status commands (+ graceful drain) (TASK-047) | ✅ done |
| State file in the user's home (port, paths) + single-instance lock + stale-state recovery (TASK-048) | ✅ done |
| Client auto-discovery, spawn-on-demand, and direct-address bypass | ⬜ todo |

## What can be tested now

The server can run in the background for one person: start it, ask whether it is running, and stop it. Stopping
lets work in progress save first. A second background server for the same person is refused, and its log file stays
a fixed size. It picks a free port and records where it listens. Clients cannot find it on their own yet; that comes with the last task.

## Prototype
Skipped — this is server process/lifecycle plumbing; the test suite and running the daemon are the proof.

## Next step
Begin the build, starting with the daemon lifecycle commands and the home-folder state file.
