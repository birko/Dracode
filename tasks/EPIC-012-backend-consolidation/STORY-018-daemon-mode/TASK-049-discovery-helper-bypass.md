---
id: TASK-049
parent: STORY-018
feature: FEATURE-020
status: done
priority: P2
assignee: ai
created: 2026-06-11
depends-on: [TASK-048, TASK-032]
blocks: []
pr: 139
github-issue: null
jira-key: null
---

# Client discovery helper + loopback auth-bypass

> Unblocked 2026-12-22 — TASK-048 is done; this task was merged in PR #139 and the field was left behind.

## Context

Shared library helper (in `DraCode.KoboldLair` or a new `DraCode.KoboldLair.Discovery`) used by all clients to find/spawn a local daemon, plus wiring the loopback auth-bypass token. **Consumed by STORY-019 (CLI)** and other EPIC-013 clients — design for reuse. The `"local-trust-bypass"` token in `daemon.json` is the concrete handle for TASK-032's loopback bypass.

**From TASK-048 (2026-12-02):**
- `daemon.json` carries a random `token`, made fresh on each start (32 bytes, base64url). The file is readable by its
  owner only: 0600 on Unix, an owner-only ACL on Windows.
- The open loopback bypass (`Authentication:Daemon:LoopbackBypass`) trusts every process that can reach loopback,
  including other OS users on a shared machine.
- Decide here how a client presents the token, and whether presenting it replaces the open bypass for the daemon.

## Acceptance criteria

- [x] `DaemonInfo? TryFindLocalDaemon()` — reads `daemon.json`, checks PID alive + `GET /`
- [x] `DaemonInfo SpawnLocalDaemon()` — forks `server --daemon`, waits for ready
- [x] `--server <url>` client flag bypasses local lookup, talks to URL directly (auths via STORY-017)
- [x] Loopback bind → bypass token honoured by TASK-032; **non-loopback bind never gets the bypass**
- [x] Stale `daemon.json` (post `kill -9`) handled; `stop --force` recovery path documented
- [x] Two concurrent spawns: lock-file loser connects to the winner's daemon
- [x] Tests: discovery against a live + a stale state file; bypass only under loopback

## Out of scope

- The CLI verbs that call this (STORY-019)

## Human test plan

- [x] With a daemon running, a fresh client call auto-discovers it (no spawn); kill -9 the daemon, call again → stale file detected and a new daemon spawned; confirm a non-loopback bind still requires a token

## Implementation plan

Decided with the user 2026-12-02:

- **The daemon requires its token.** JWT is off by default, so before this any local process could drive the daemon,
  another OS user's included.
  - A request carrying the token (`Authorization: Bearer`, or `?token=` for a socket) runs as the daemon's owner with
    every permission.
  - Without it: with JWT off, nothing gets in (401). With JWT on, the JWT rules decide as on any server: a valid JWT
    passes, and sign-in stays open.
  - The daemon ignores the open loopback bypass, logging a warning if it is configured.
  - Only the owner can read `daemon.json` (TASK-048), so only the owner gets in.
- **The helper** is a new project, `DraCode.KoboldLair.Discovery` (net10, no other dependencies). `daemon.json`'s format
  (`DaemonPaths`, `DaemonState`, `DaemonStateFileSecurity`) moved into it, and the server references it.
- **The token check** is DraCode's own: a daemon-only middleware, `DaemonTokenGate`. It works with JWT off, which
  Birko's security pipeline does not cover.

## Notes

- **Done 2026-12-02.**
  - `LocalDaemon.TryFindLocalDaemonAsync`: a running state (live pid, not reused) that answers `GET /` with its token.
  - `SpawnLocalDaemonAsync`: runs `server --daemon`, then waits for whichever daemon answers. When two clients start one
    at once, the loser's daemon exits on the lock and both return the winner's.
  - `ConnectAsync(serverUrl, token, spawn)`: a named server (`--server`) is used as it is, with no lookup and no spawn.
    Otherwise it finds or starts the local daemon.
  - `--stop --force` kills the daemon at once: the recovery for one that does not answer. A stale file is removed by
    `--stop` either way.
  - `--status` probes with the token.
- **Found by the human test.**
  - A .NET 10 file-based client crashed reading `daemon.json`: reflection-based JSON is off there, as in trimmed and
    AOT builds.
  - `DaemonState` now uses a source-generated context.
  - The Discovery project is `IsAotCompatible`, with IL2026 and IL3050 as errors. Putting the reflection read back
    fails its build with both.
- **Tests.**
  - `DaemonDiscoveryTests` (7) on the real executable:
    - the token by header or query, and 401 without it or with a wrong one;
    - with JWT on, the bypass configured but ignored, and the token acting with every permission;
    - discovery of a live daemon;
    - after a kill: stale, not found, and a new spawn;
    - two spawns at once landing on one daemon;
    - `ConnectAsync` with a named server and with the local daemon;
    - `--stop --force`.
  - `DaemonProcessTestBase` now holds the process harness that `DaemonEndToEndTests` used.
  - Mutations: an open gate, the bypass kept, and a spawn that does not wait for the winner each fail a test.
  - Full suite 974/974.
- **Human test**, with a file-based client referencing only the Discovery project:
  - A fresh call found the running daemon in about 0.3 s, without spawning.
  - Its `GET /` returned 401 without the token and 200 with it.
  - After `taskkill /F`, `--status` reported stale (exit 1), and the next call started a new daemon in 2.6 s.
  - A daemon bound to `0.0.0.0`, reached from the LAN address with no token, returned 401.
  - The real `~/.koboldlair` was never created.

