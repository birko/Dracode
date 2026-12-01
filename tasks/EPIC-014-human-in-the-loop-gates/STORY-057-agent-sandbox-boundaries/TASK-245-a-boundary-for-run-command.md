---
id: TASK-245
parent: STORY-057
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-052]
pr: null
github-issue: null
jira-key: null
---

# A boundary for `run_command`

## Context

Found 2026-12-01 at TASK-041's close. Birko's `RunCommandTool` runs a shell command with the agent's working directory
(a project's workspace, an ad-hoc run's worktree) and a timeout, and nothing else: `cat ../../secret`, `rm -rf` on a
home folder, a network call — anything the server process may do. The file tools are path-checked; the shell is not.

Kobolds need the shell to build and test (`npm test`, `dotnet build`, `pytest`), so it cannot simply go.

**Needs a grill first** (`grill-me`): the shape of the boundary. Candidates, alone or together:
- an OS-level boundary: the command in a container (Docker) or as a restricted user, with only the workspace mounted
  writable;
- a command allowlist or denylist per project (weak on its own: a shell can do anything through an allowed tool);
- a person's approval for commands outside a safe set (EPIC-014's gates);
- per `SandboxMode` (TASK-246): which mode gets which boundary.

Where it lives: probably in Birko (`RunCommandTool`, an executor the host supplies) with DraCode choosing per project.

## Acceptance criteria

- [ ] The boundary is decided (grill) and recorded as a decision
- [ ] A command in the sandbox cannot read or write outside the workspace or worktree and the granted paths, in the
      modes that promise it
- [ ] Builds and tests a Kobold runs today still work
- [ ] Tests: a command reading `../` outside is refused or cannot see it; a build in the workspace works

## Out of scope

- File tools (already checked; symlinks are Birko TASK-1038 / TASK-1039)

## Human test plan

- [ ] On a throwaway server, a Kobold run asked to `cat` a file outside its workspace cannot read it, and the same run
      can still build its project

## Implementation plan

_Populated by `/tasks plan TASK-245` — leave empty until then._
