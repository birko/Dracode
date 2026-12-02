---
id: TASK-047
parent: STORY-018
feature: FEATURE-020
status: done
priority: P2
assignee: ai
created: 2026-06-11
depends-on: [TASK-111, TASK-136]
blocks: [TASK-048]
pr: null
github-issue: null
jira-key: null
---

# Daemon lifecycle flags

## Context

`--daemon` / `--stop` / `--status` flags on `KoboldLair.Server`. Detach from terminal, PID + lock file, log rotation. `--stop` hooks into the **existing `GracefulShutdownCoordinator`** (confirmed present) to drain in-flight Kobolds before exit. `--status` reuses the existing `GET /` health endpoint.

## Acceptance criteria

- [x] `--daemon` detaches (Windows: `DETACHED_PROCESS`, which supersedes `CREATE_NO_WINDOW`; Unix: `setsid` + `exec`, the managed stand-in for a double fork), writes PID, logs to `~/.koboldlair/daemon.log`
- [x] `--stop` reads PID, drains via `GracefulShutdownCoordinator` (now the host's own graceful stop, TASK-121), terminates, removes state
- [x] `--status` checks PID liveness + `GET /`, prints state
- [x] `~/.koboldlair/daemon.lock` (`FileShare.None`) prevents a second daemon per user
- [x] Log rotation: roll at 10 MB to `daemon.log.1`, keep 3 generations
- [x] Working directory set to `~/.koboldlair/` (not spawner cwd)
- [x] Tests: lifecycle transitions; lock blocks a second daemon

## Out of scope

- Dynamic port + state-file contents (TASK-048)
- Discovery helper + auth bypass (TASK-049)

## Human test plan

- [x] `server --daemon` → detaches, returns terminal; `--status` shows running; `--stop` drains and removes the lock; second `--daemon` while one runs is refused by the lock

## Implementation plan

Decided with the user 2026-12-02:

- **Stop signal.** `--stop` sends an OS signal: SIGTERM on Unix, which the host already treats as a graceful stop. On
  Windows it sets a named event per home folder (`Local\koboldlair-daemon-<hash>`), which the daemon waits on and
  answers with `StopApplication()`.
  - There is no `GracefulShutdownCoordinator` any more. TASK-121 made the host's own stop do the draining: each
    Kobold's plan is saved, then `ShutdownFlushService` runs.
  - `--stop` waits for the daemon's shutdown budget plus 15 s, then kills it.
- **Log file.** It comes from Birko first: a rolling-file `ILoggerProvider`, requested as Birko TASK-1044 and built as
  `Birko.Logging.File` (10 MB, 3 generations).
- **State file.** `daemon.json` starts now with `pid`, `startedAt`, `addresses` and `shutdownTimeoutSeconds`.
  TASK-048 adds the ephemeral port, token, owner and version.

## Notes

- **Built 2026-12-02** (`DraCode.KoboldLair.Server/Daemon/`):
  - `DaemonPaths`: `~/.koboldlair`, or `KOBOLDLAIR_HOME`.
  - `DaemonLock`: `FileShare.None`, `DeleteOnClose`. The OS releases it when the process dies.
  - `DaemonState`: written atomically. It reads Running only when the pid is alive and that process started no later
    than `startedAt`, so a reused pid reads Stale.
  - `DaemonCli` (`--daemon`, `--stop`, `--status`):
    - Exit codes: 0 running, 1 stale, 3 not running.
    - On Windows, `--daemon` starts the server through CreateProcess with DETACHED_PROCESS, a new process group and no
      inherited handles. It tries to break away from the caller's job first.
    - On Unix it starts the server under `setsid sh -c 'exec … </dev/null'`.
    - It returns once `daemon.json` names the new pid.
  - `DaemonHost`, active under `--daemon-run`:
    - It takes the lock before the host is built (exit 2 when another daemon holds it) and clears the console logging.
    - It resolves a relative `ProjectsPath` against the content root, which the spawner passes as `--contentRoot`.
      `user-settings.json` is read beside the settings.
    - It writes the state on `ApplicationStarted` and removes it on `ApplicationStopped`, after the drain.
- **Tests.**
  - `DaemonLifecycleTests` (12): paths, the lock, Running / NotRunning / Stale including a reused pid, stopping a
    stale file, status exit codes, the start arguments, the projects path and the verbs.
  - `DaemonEndToEndTests` runs the real executable: `--daemon`, `--status`, a second `--daemon` refused, `--stop`,
    and state and lock gone, all in about 3 s. Its last assertion reads the graceful stop's line in `daemon.log`.
  - Mutations: dropping the pid-reuse check fails the status test, a fully shared lock fails the lock test, and a
    daemon waiting on the wrong event fails the end-to-end test.
  - Full suite 958/958.
- **Human test, by hand** on a scratch `KOBOLDLAIR_HOME` (Testing, port 57217):
  - `--daemon` returned in 2.2 s. `--status` printed running with "GET / answered".
  - A second `--daemon` was refused with "already running".
  - `--stop` stopped it and left the home empty. Afterwards `--status` printed not running (exit 3).
  - Started from one shell, the daemon was still running from another shell and folder, and stopped from there.
  - Not checked: closing the terminal window itself; the detach flags and the new process group are there for it.
- **The log** (`Birko.Logging.File`, Birko 7e3456f0, imported in the server project): `AddBirkoRollingFile(daemon.log)` in
  `DaemonHost`.
  - `KoboldLair:Daemon:LogMaxBytes` (default 10 MB) and `LogRetainedFiles` (default 3) set the limits.
  - A line the file cannot take is dropped and reported once, in `daemon.log.errors`.
- **Birko TASK-1044's human test**, run on this daemon (20 KB, 3 generations):
  - About 900 request lines rolled into `.1` to `.3`, each under 20 KB, never a `.4`, with the newest lines in
    `daemon.log`.
  - A byte-range lock on the file: the daemon kept running and answering, the lines written meanwhile were dropped, one
    error was reported, and logging resumed after the unlock. (Windows will not open the file exclusively while the
    writer holds it.)
  - `Logging:LogLevel:Default=Warning` stops the Microsoft Information lines. DraCode's own categories are named at
    Information in `appsettings.json`, so they stay.
  - `Logging:BirkoRollingFile:LogLevel:Default=Error` leaves the file empty.
  - Reported to the framework session.
- The real `~/.koboldlair` was never created: every run used a scratch `KOBOLDLAIR_HOME`.

