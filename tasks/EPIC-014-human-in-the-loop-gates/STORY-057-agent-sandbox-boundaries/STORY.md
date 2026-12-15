---
id: STORY-057
parent: EPIC-014
status: done
created: 2026-12-01
---

# An agent's reach ends where its sandbox says

## User story

As a person running KoboldLair on my own machine, I want what an agent can touch to end where its project's sandbox
says, for shell commands as well as file tools, so that a confused or misled agent cannot read or change files outside
its work.

## Behaviour

- Found 2026-12-01 at TASK-041's close. The file tools (read, write, edit, append, list, search) check every path against
  the workspace or worktree and the project's granted paths (Birko's `PathHelper.IsPathSafe`; Birko TASK-1038 makes it
  follow links). Two things do not:
  - `run_command` (Birko's `RunCommandTool`) starts a shell in the working directory with only a timeout: the command
    itself can read and write anything the server process can.
  - A project's `Security.SandboxMode` (`workspace`, `relaxed`, `strict`) is stored, set and documented as security
    modes, but nothing reads it: every project behaves the same.
- TASK-245 decides and builds the boundary for shell commands; TASK-246 makes the sandbox mode mean what it says, or
  removes it.

## Tasks

- TASK-245: A boundary for `run_command`
- TASK-246: Sandbox mode enforced, or removed
- TASK-270: Commits need a committer identity
- TASK-273: `run_command` fails before the workspace folder exists
- TASK-278: Post-task verification bypasses the command sandbox
