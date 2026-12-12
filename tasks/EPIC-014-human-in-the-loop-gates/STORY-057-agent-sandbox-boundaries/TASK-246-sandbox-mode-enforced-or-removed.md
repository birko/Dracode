---
id: TASK-246
parent: STORY-057
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-053]
pr: 172
github-issue: null
jira-key: null
---

# Sandbox mode enforced, or removed

## Context

Found 2026-12-01 at TASK-041's close. A project's `Security.SandboxMode` is stored (`SecurityJson`), set through
`IProjectRepository.SetSandboxModeAsync` and documented in CLAUDE.md as security modes:

- `workspace` — only the project workspace (the default)
- `relaxed` — workspace and allowed external paths
- `strict` — minimal access, explicit allowlist only

Nothing outside the repositories reads it. Every project behaves as `relaxed`: the workspace and its granted paths are
always open to the file tools, whatever the mode says. A person who set `workspace` or `strict` is told something that
is not so.

**Decided 2026-12-08 (with TASK-245): enforce.**
- **The modes.**
  - `workspace`: the workspace only, network on.
  - `relaxed`: the workspace and the granted paths, network on.
  - `strict`: the workspace only, no network for commands.
  These hold for the file tools and `run_command` alike.
- **Migration.** A project in `workspace` mode that already has granted paths moves to `relaxed` once, at startup,
  logged, so it keeps what it has today.
- **Granting a path** to a project in `workspace` mode switches it to `relaxed`, and says so.

## Acceptance criteria

- [x] Decided: enforce the modes (and what `strict` allows), or remove the setting (above)
- [x] If enforced: Drake gives a Kobold the granted paths only in `relaxed`; `strict` is defined and enforced; tests for
      each mode (`SandboxModeTests`)
- [x] ~~If removed:~~ (not removed) the setting, its column use and its documentation go; nothing reads a mode
- [x] CLAUDE.md now describes the modes as enforced

## Out of scope

- The shell boundary (TASK-245), though the decision here should say which mode gets which shell boundary

## Human test plan

- [x] A project in `workspace` mode with a granted external path: a Kobold cannot read the granted path (if enforced)
      **Not run live:** it needs a Kobold run with a model. A grant now moves the project to relaxed, so set the mode
      back to `workspace` after granting. `SandboxModeTests` checks that no granted path reaches the Kobold's options.

## Implementation plan

1. `Models/Configuration/SandboxModes`:
   - `Normalize`;
   - `GrantsExternalPaths` (relaxed only);
   - `AllowsNetwork` (not strict);
   - `RelaxForGrantedPaths`.
2. `Drake.GrantedPathsFor` gives a Kobold its granted paths only in relaxed mode; `ProjectCommandSandbox` (TASK-245)
   uses the same rules for commands.
3. Both repositories' `AddAllowedExternalPathAsync` move a project in workspace mode to relaxed. Warden's
   `manage_external_paths` says so (`getSandboxMode`).
4. At startup, `ProjectService.RelaxProjectsWithGrantedPathsAsync` moves projects already holding grants in workspace mode
   to relaxed, logged.
5. The Settings tab shows the mode and what it allows.

## Notes

- 2026-12-08: `SandboxModeTests` (15), with the mutations in TASK-245's notes. Status `verify` until the human test runs.
- The mode is set as before (`IProjectRepository.SetSandboxModeAsync`); no new place to set it was asked for.
- **Live (2026-12-12, scratch daemon, pi-zai):** a project cannot stay in `workspace` mode with a grant (every start
  relaxes it), so `strict` with a granted folder stood in for it: both modes grant no external path
  (`GrantsExternalPaths`). `sandbox-strict`'s Kobold was refused `read_file` on the granted file ("Access denied. Path
  must be in workspace or an allowed external path.") and still ran its `hello.py`; `sandbox-relaxed`, the control, read
  it. On Windows `run_command` is not bounded (TASK-245: the clean environment only): the relaxed run's `cat` read it.
