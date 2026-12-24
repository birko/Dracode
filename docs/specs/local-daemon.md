---
area: local-daemon
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Discovery/DaemonPaths.cs
  - DraCode.KoboldLair.Discovery/DaemonState.cs
  - DraCode.KoboldLair.Discovery/DaemonStateFileSecurity.cs
  - DraCode.KoboldLair.Discovery/LocalDaemon.cs
  - DraCode.KoboldLair.Server/Daemon/DaemonCli.cs
  - DraCode.KoboldLair.Server/Daemon/DaemonCommandLine.cs
  - DraCode.KoboldLair.Server/Daemon/DaemonHost.cs
  - DraCode.KoboldLair.Server/Daemon/DaemonLock.cs
  - DraCode.KoboldLair.Server/Daemon/DaemonTokenGate.cs
shaped-by: [FEATURE-020, FEATURE-026]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Local daemon

## Purpose

A person can run the KoboldLair server on their own machine as a background process that outlives the terminal: one per user, started, stopped and checked from the server's command line. The daemon records where it listens and a secret token in a file only its owner can read, so .NET clients on the same machine can find it, start it when it is missing and connect to it, while other local users are kept out.

## Requirements

### Requirement: Daemon command-line verbs

The system SHALL treat `--daemon`, `--stop` and `--status` on the server's command line as commands that do their work, print one line and exit without starting a server in that process. When several daemon flags are given, the first one on the command line decides.

#### Scenario: Asking for the status

- **Given** the server executable
- **When** it is run with `--status`
- **Then** it prints one status line and exits, and no server is started

#### Scenario: Two flags at once

- **Given** a running daemon
- **When** the server is run with `--status --stop`
- **Then** it reports the status and does not stop the daemon

### Requirement: Daemon home folder

The system SHALL keep each user's daemon files in one home folder: `.koboldlair` under the user's profile folder, or the folder named by `KOBOLDLAIR_HOME` when that variable is not blank. The folder holds `daemon.json`, `daemon.lock` and `daemon.log`, is created when missing (mode 0700 on Unix), and is the daemon's working directory.

#### Scenario: Default home

- **Given** `KOBOLDLAIR_HOME` is not set
- **When** a daemon is started
- **Then** its files are in `~/.koboldlair` and that folder is its working directory

#### Scenario: Home moved by a variable

- **Given** `KOBOLDLAIR_HOME` is `/srv/kobold`
- **When** `--status` is run
- **Then** it looks for `/srv/kobold/daemon.json`

### Requirement: Starting a detached daemon

The system SHALL, on `--daemon`, start a separate server process that has no console and outlives the terminal, wait until that process has written its state file, then print its pid, bound addresses and log file and exit with code 0.

#### Scenario: Successful start

- **Given** no daemon is running
- **When** `--daemon` is run
- **Then** it returns with code 0 after printing `KoboldLair daemon started (pid …) on …; log: …`, and the server keeps running

### Requirement: Start refused while a daemon runs

The system SHALL not start a second daemon when the state file names a live one: `--daemon` prints that it is already running, with its pid, and exits with code 1.

#### Scenario: Second start

- **Given** a daemon with pid 4242 is running
- **When** `--daemon` is run again
- **Then** it prints `KoboldLair daemon already running (pid 4242).` and exits with code 1

### Requirement: Start clears a stale state file

The system SHALL remove a state file whose daemon is no longer alive before `--daemon` starts a new one.

#### Scenario: Start after a crash

- **Given** a `daemon.json` left by a daemon that was killed
- **When** `--daemon` is run
- **Then** the old file is removed and a new daemon starts

### Requirement: Failed or slow start is reported

The system SHALL exit `--daemon` with code 1 and name the log file when the new process exits before it is ready, or when it has not reported ready within 90 seconds. A process that is only slow is left running.

#### Scenario: Daemon dies while starting

- **Given** a configuration that makes the server stop at startup
- **When** `--daemon` is run
- **Then** it prints that the daemon exited while starting and to see `daemon.log`, and exits with code 1

#### Scenario: Not ready in time

- **Given** a daemon still starting after 90 seconds
- **When** the wait ends
- **Then** `--daemon` prints that it did not report ready within 90 s and exits with code 1 without killing it

### Requirement: Daemon inherits the start folder's settings

The system SHALL run the daemon with the arguments given to `--daemon` and the starter's content root (`--contentRoot` when given, else the current folder). A relative projects path (default `./projects`) and `user-settings.json` are resolved against that content root, not against the daemon's home.

#### Scenario: Started from a checkout

- **Given** a folder `/work/server` with the default projects path
- **When** `--daemon` is run from it
- **Then** the daemon uses `/work/server/projects` and `/work/server/user-settings.json`

#### Scenario: Content root given

- **Given** the current folder is not the server's folder
- **When** `--daemon --contentRoot /work/server` is run
- **Then** the daemon reads its settings from `/work/server`

### Requirement: One daemon per home

The system SHALL let only one daemon run per home folder: a daemon holds `daemon.lock` exclusively for its whole life, and a daemon process that cannot take the lock exits with code 2 before it builds a server. The lock is freed when the process ends, however it ends.

#### Scenario: Two starts at once

- **Given** two `--daemon` commands run at the same moment
- **When** both start a process
- **Then** one process takes the lock and serves, and the other exits with code 2

#### Scenario: After a crash

- **Given** a daemon that was killed
- **When** a new daemon starts
- **Then** the lock is free and it starts

### Requirement: Default listen address

The system SHALL have a daemon listen on a free port of `127.0.0.1` when no address is configured. Any configured address is kept: `urls` (also `--urls` or `ASPNETCORE_URLS`), `http_ports`, `https_ports` or an entry under `Kestrel:Endpoints`.

#### Scenario: Nothing configured

- **Given** no address setting
- **When** the daemon starts
- **Then** it listens on `http://127.0.0.1:` with a port the system chose, and records it

#### Scenario: Address configured

- **Given** `--daemon --urls http://127.0.0.1:5005`
- **When** the daemon starts
- **Then** it listens on port 5005

### Requirement: State file content

The system SHALL write `daemon.json` once the daemon is listening, with `pid`, `startedAt` (UTC), `addresses`, `port` (of the first bound address), `token`, `ownerUser`, `serverVersion` and `shutdownTimeoutSeconds`.

#### Scenario: Reading the state after a start

- **Given** a daemon listening on `http://127.0.0.1:51234`
- **When** its owner opens `daemon.json`
- **Then** it shows that address, port 51234, the process id and the token

### Requirement: State file is private and written whole

The system SHALL give `daemon.json` owner-only access (mode 0600 on Unix; on Windows an access list with only the current user and nothing inherited), applied before the token is readable by anyone else. It is written to a temporary file and moved into place, so no reader sees part of it.

#### Scenario: Another local user

- **Given** a running daemon and another ordinary user on the machine
- **When** that user tries to read `daemon.json`
- **Then** the operating system refuses

### Requirement: Fresh token per start

The system SHALL create a new random token of 32 bytes, written as base64url, at every daemon start. A token from an earlier start is no longer the daemon's token.

#### Scenario: Restart

- **Given** a client holding the token of the previous daemon
- **When** the daemon is stopped and started again
- **Then** `daemon.json` carries a different token and the old one no longer matches

### Requirement: Telling a live daemon from a stale file

The system SHALL regard a daemon as running only when the process named in `daemon.json` is alive and started no later than one second after the recorded start time. Any other named process makes the file stale. A missing or unparsable file counts as no daemon.

#### Scenario: Pid reused by another program

- **Given** a daemon that died and one of the user's own later programs that took its pid
- **When** the state is inspected
- **Then** the file is stale and no daemon is reported as running

#### Scenario: Broken file

- **Given** a `daemon.json` that is not valid JSON
- **When** `--status` is run
- **Then** it reports that the daemon is not running, with exit code 3

### Requirement: Status report

The system SHALL answer `--status` with exit code 0 when the daemon's process is running, 1 when the state file is stale, and 3 when there is no daemon. A stale file is reported with its pid and left in place.

#### Scenario: No daemon

- **Given** no state file
- **When** `--status` is run
- **Then** it prints `KoboldLair daemon is not running.` and exits with code 3

#### Scenario: Stale file

- **Given** a state file naming a dead process
- **When** `--status` is run
- **Then** it names the file and pid, says `--stop` removes it, and exits with code 1

### Requirement: Status includes a live probe

The system SHALL, for a running daemon, send `GET /` with the daemon's token (3 second timeout) and add to the status line whether it answered, the status code of a failure, or why it did not answer. The probe's result does not change exit code 0.

#### Scenario: Hung daemon

- **Given** a daemon whose process is alive but does not answer requests
- **When** `--status` is run
- **Then** the line says `GET / did not answer (…)` and the exit code is 0

### Requirement: Graceful stop

The system SHALL, on `--stop`, ask the running daemon to stop gracefully (SIGTERM on Unix, a named event tied to the home folder on Windows), wait for the process to end, print that it stopped and exit with code 0.

#### Scenario: Normal stop

- **Given** a running daemon
- **When** `--stop` is run
- **Then** the daemon shuts down, its state file is gone, and the command exits with code 0

#### Scenario: Signal cannot be delivered

- **Given** a Windows daemon whose stop event cannot be opened, such as from another logon session
- **When** `--stop` is run
- **Then** it prints that it could not signal the daemon and exits with code 1, leaving it running

### Requirement: Stop kills after the shutdown budget

The system SHALL wait on `--stop` for the shutdown time recorded in `daemon.json` (30 seconds by default, at least 1) plus 15 seconds. After that it kills the daemon and its child processes, removes the state file and exits with code 1.

#### Scenario: Daemon that will not end

- **Given** a daemon with the default shutdown time that ignores the stop
- **When** 45 seconds have passed since `--stop`
- **Then** it is killed, the message says it did not stop within 45 s, and the exit code is 1

### Requirement: Forced stop

The system SHALL, on `--stop --force`, kill the running daemon and its child processes at once, without a graceful stop, remove the state file and exit with code 0.

#### Scenario: Forcing a hung daemon

- **Given** a daemon that no longer answers
- **When** `--stop --force` is run
- **Then** it is killed immediately and the line ends with `killed (--force).`

### Requirement: Stop with nothing running

The system SHALL exit `--stop` with code 0 when no daemon runs, and remove a stale state file when it finds one, saying so.

#### Scenario: Already stopped

- **Given** no state file
- **When** `--stop` is run
- **Then** it prints `KoboldLair daemon is not running.` and exits with code 0

#### Scenario: Stale file

- **Given** a state file naming a dead process
- **When** `--stop` is run
- **Then** the file is removed and the exit code is 0

### Requirement: Clean-up on a graceful stop

The system SHALL remove `daemon.json` and release the lock only after all of the daemon's services have stopped, and only remove a state file that names its own process.

#### Scenario: Work still being saved

- **Given** a daemon asked to stop while its services are finishing
- **When** a client reads the state before they finish
- **Then** `daemon.json` is still there, and it disappears once they have stopped

### Requirement: Daemon log file

The system SHALL send all of a daemon's logging to `daemon.log` in its home. The file rolls before a line would take it past `KoboldLair:Daemon:LogMaxBytes` (default 10,485,760 bytes), and `KoboldLair:Daemon:LogRetainedFiles` older files are kept (default 3) as `daemon.log.1` onwards, `.1` the newest.

#### Scenario: Full log

- **Given** default settings and a `daemon.log` at its size limit
- **When** another line is logged
- **Then** the file becomes `daemon.log.1`, a new `daemon.log` starts, and a fourth older file is deleted

### Requirement: Log write failures do not stop the daemon

The system SHALL drop a log line it cannot write and keep running, recording the failure with its time in `daemon.log.errors`, once until a write succeeds again.

#### Scenario: Log cannot be written

- **Given** a daemon whose `daemon.log` cannot be opened
- **When** several lines are logged
- **Then** they are dropped, `daemon.log.errors` gets one entry, and the daemon goes on serving

### Requirement: The token opens the daemon

The system SHALL accept the daemon's token as `Authorization: Bearer <token>`, or as the `token` query parameter when there is no bearer header. A request carrying it that is not already signed in runs as one fixed local user (the all-zero user id) holding every permission.

#### Scenario: Token in the header

- **Given** a running daemon
- **When** a client sends `GET /` with the bearer token from `daemon.json`
- **Then** it is answered

#### Scenario: Token in a socket address

- **Given** a client that cannot set headers on a socket
- **When** it opens `/dragon?token=<token>`
- **Then** it passes the daemon's check

### Requirement: No entry without the token when sign-in is off

The system SHALL answer 401 to a request that does not carry the daemon's token when JWT sign-in is off, whatever the path.

#### Scenario: Another local user calls

- **Given** a daemon with sign-in off
- **When** a request without a token, or with a wrong one, is sent to `/`
- **Then** the answer is 401

### Requirement: Sign-in rules apply when sign-in is on

The system SHALL, on a daemon with JWT sign-in on, pass a request without the daemon's token on to the server's normal sign-in rules instead of refusing it at the daemon's check.

#### Scenario: Valid sign-in token

- **Given** a daemon with JWT sign-in on
- **When** a request carries a valid JWT and not the daemon's token
- **Then** it is handled under that JWT's own permissions

### Requirement: Loopback bypass is ignored by a daemon

The system SHALL never use the open loopback bypass on a daemon. With sign-in on and `Authentication:Daemon:LoopbackBypass` on, a daemon turns the bypass off and logs a warning that it is ignored.

#### Scenario: Bypass configured

- **Given** a daemon with sign-in and `LoopbackBypass` both on
- **When** a local request without a token calls a route that needs sign-in
- **Then** the bypass does not let it in

### Requirement: Finding the local daemon

The system SHALL offer .NET clients a lookup that returns the daemon's address, token, pid, version and start time only when the state file names a live daemon that answers `GET /` with its token successfully within 3 seconds, and otherwise returns nothing. It probes the first recorded address.

#### Scenario: Daemon answers

- **Given** a running daemon
- **When** a client looks for it
- **Then** it gets the address and token to use

#### Scenario: Daemon was killed

- **Given** a stale `daemon.json`
- **When** a client looks for a daemon
- **Then** it gets nothing, and the file is left as it is

### Requirement: Wildcard addresses reached through loopback

The system SHALL turn a recorded address bound to every interface (`0.0.0.0`, `[::]`, `+` or `*`) into `127.0.0.1` with the same port when a client or `--status` contacts the daemon.

#### Scenario: Bound to every interface

- **Given** a daemon bound to `http://0.0.0.0:57087`
- **When** a client looks for it
- **Then** it is given `http://127.0.0.1:57087/`

### Requirement: Starting a daemon from a client

The system SHALL let a .NET client start a daemon from a given server executable, with extra arguments, environment changes and a working folder (default: the executable's folder), and return the daemon that answers. When another start wins, the client gets the winner. When the start command finishes but no daemon answers within the wait (default 90 seconds), it fails with an error giving the starter's output and the log path.

#### Scenario: Two clients at once

- **Given** no daemon and two clients that start one at the same moment
- **When** both calls return
- **Then** both hold the address and token of the same daemon

#### Scenario: Server cannot start

- **Given** a server that exits during startup
- **When** a client starts it and the wait passes
- **Then** the client gets a "No KoboldLair daemon answered" error naming `daemon.log`

### Requirement: Choosing what a client connects to

The system SHALL connect a client to a named server address with the token the client supplied, without looking for, starting or probing anything. With no address, or a blank one, it uses the local daemon and starts one when none is found.

#### Scenario: Named server

- **Given** a running local daemon and a client told to use `https://kobold.example`
- **When** it connects
- **Then** it gets that address and its own token, marked as not the local daemon

#### Scenario: No server named

- **Given** no server address and no running daemon
- **When** the client connects
- **Then** a local daemon is started and its address and token are returned
