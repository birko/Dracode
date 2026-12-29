---
id: TASK-408
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-204, SH-205, SH-206, SH-207]
pr: null
github-issue: null
jira-key: null
---

# The local daemon: failures that are not explained

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-204 (P3).** A stale state file whose pid was reused by a protected or system process crashes --daemon, --stop, --status and client discovery instead of reading as stale.
  - Where: `DraCode.KoboldLair.Discovery/DaemonState.cs:110`
  - When: The daemon is killed or Windows restarts, and its old pid now belongs to a protected or system process.
  - Needs: daemon mode on Windows
  - Fix: Catch Win32Exception in IsAlive and return false: the user's own daemon is always readable.
- **SH-205 (P3).** SpawnLocalDaemonAsync leaks other exceptions where DaemonUnavailableException is documented ("Thrown when no local daemon could be found or started").
  - Where: `DraCode.KoboldLair.Discovery/LocalDaemon.cs:106`
  - When: A client starts the daemon with a wrong executable path, or the starter takes longer than Wait.
  - Needs: a client using DraCode.KoboldLair.Discovery to start the daemon
  - Fix: Turn Win32Exception and a timeout not asked for by ct into DaemonUnavailableException with the log path.
- **SH-206 (P3).** A daemon that fails before its log is set up is reported as "see daemon.log", but nothing is written there.
  - Where: `DraCode.KoboldLair.Server/Daemon/DaemonCli.cs:78; Program.cs:75; Daemon/DaemonHost.cs:49-54`
  - When: --daemon with a malformed appsettings.json, LogMaxBytes = 0, or a setting that Program.cs refuses before Build (such as JWT on with no secret).
  - Needs: a broken or refused configuration
  - Fix: Catch startup exceptions in the daemon run and append them to daemon.log (or have the child write a startup-error file the spawner prints).
- **SH-207 (P3).** On Windows --stop cannot signal the daemon when KOBOLDLAIR_HOME differs only by a trailing separator.
  - Where: `DraCode.KoboldLair.Discovery/DaemonPaths.cs:22,40`
  - When: Windows, daemon started with KOBOLDLAIR_HOME=C:\kl and stopped with KOBOLDLAIR_HOME=C:\kl\.
  - Needs: KOBOLDLAIR_HOME set, spelled differently in the two shells
  - Fix: Path.TrimEndingDirectorySeparator in DaemonPaths.At.

## Acceptance criteria

- [ ] SH-204 no longer happens
- [ ] SH-205 no longer happens
- [ ] SH-206 no longer happens
- [ ] SH-207 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-408` — leave empty until then._
