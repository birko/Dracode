---
id: TASK-048
parent: STORY-018
feature: FEATURE-020
status: done
priority: P2
assignee: ai
created: 2026-06-11
depends-on: [TASK-047]
blocks: [TASK-049]
pr: null
github-issue: null
jira-key: null
---

# Dynamic port + daemon.json state + absolute ProjectsPath

## Context

The daemon binds an **ephemeral free port** (not the fixed dev port) and records it, plus PID/token/owner/version, in `~/.koboldlair/daemon.json`. Because `KoboldLair.ProjectsPath` defaults to a **relative** `./projects`, the daemon must resolve it to an **absolute** path at startup — otherwise setting the working dir to `~/.koboldlair/` (TASK-047) silently relocates project storage.

## Acceptance criteria

- [x] Daemon binds an ephemeral free port; writes `{ pid, port, token, startedAt, ownerUser, serverVersion }` to `daemon.json`
- [x] `ProjectsPath` resolved to an absolute path at startup; verified projects read/write from the original configured location regardless of working dir
- [x] `daemon.json` removed on graceful stop; survives across a `cd` in the spawning shell
- [x] `serverVersion` recorded so clients can detect a stale daemon after upgrade
- [x] Tests: port written matches the listening port; absolute ProjectsPath holds after a working-dir change

## Out of scope

- Reading the file from clients (TASK-049)

## Human test plan

- [x] Start daemon from a shell `cd`'d into an unrelated folder → confirm projects still land in the configured `ProjectsPath`, and `daemon.json` shows the live ephemeral port

## Implementation plan

Decided with the user 2026-12-02:

- **Address.** A free loopback port (`http://127.0.0.1:0`) unless an address is configured: `urls` (also
  `ASPNETCORE_URLS` and `--urls`), `http_ports`, `https_ports`, or Kestrel endpoints. A configured address is kept.
- **Token.** A random secret made fresh on each start: 32 bytes, base64url. `daemon.json` is readable by its owner only:
  mode 0600 on Unix, and on Windows an ACL granting only the current user, with inheritance removed. The home folder is
  0700 on Unix. TASK-049 decides how a client presents the token. It can replace the open loopback bypass, which trusts
  every OS user who can reach loopback.
- The absolute `ProjectsPath` was already done in TASK-047, resolved against the content root the spawner passes.

## Notes

- **Done 2026-12-02.**
  - `DaemonState` gains `port` (from the first bound address), `token`, `ownerUser` (`Environment.UserName`) and
    `serverVersion`. The version is the server's informational version, which carries the commit:
    `1.0.0+01ccee0…`. JSON escaping is relaxed, so the `+` is written as is.
  - The file is written owner-only to a temporary file, then moved into place (`DaemonStateFileSecurity`).
  - `DaemonHost.DefaultUrls` holds the free-port rule. `DaemonPaths.EnsureHome` creates the home folder.
- **Tests.**
  - `DaemonEndToEndTests` gained 3 tests, all on the real executable:
    - no address configured: a free 127.0.0.1 port, the same port in the file as it listens on, owner, version, a
      43-character token, an owner-only file, and a new token on each start;
    - a configured address is kept;
    - started from another folder, a relative `ProjectsPath` lands there and not in the daemon's home.
  - `DaemonLifecycleTests` gained 6: five ways an address counts as configured, and owner-only access.
  - Mutations: with no free-port default, 2 tests fail; with a plain write, 2 fail; with the projects path left
    relative, 1 fails. Full suite 967/967.
- **Human test**, run on Windows:
  - The shell sat in an unrelated folder, with no address configured.
  - The daemon listened on 127.0.0.1:50496, which `daemon.json` recorded, and `GET /` on that port returned 200.
  - The database went to the configured `ProjectsPath`, and the unrelated folder stayed empty.
  - `icacls` showed `daemon.json` with the owner alone, `(F)`.
  - `--stop` removed the file.

