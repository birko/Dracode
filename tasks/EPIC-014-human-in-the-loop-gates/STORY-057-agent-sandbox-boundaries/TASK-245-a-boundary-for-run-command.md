---
id: TASK-245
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
findings: [FIELD-052]
pr: 172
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

**Grilled 2026-12-08.**

**What a command can reach today, worst first:**
1. The server's environment: the JWT secret, the master key, provider keys; `env` prints them.
2. The server's HOME: the data-protection keys, and package caches shared by every project.
3. Every project and `koboldlair.db` under `/data`.
4. The network.

**Decided, in layers:**
- **Everywhere, every OS.** Every command gets a clean environment: an allowlist, no server secrets. Its HOME, TEMP
  and package caches (npm, NuGet, pip, dotnet) are per project, in the project's KoboldLair folder (`.sandbox/`), never
  in an imported repository. Caches are not shared: one project cannot plant a package another uses.
- **On Linux where bubblewrap runs.** The command sees only its project's folder (and an imported project's source
  folder) read-write, plus system folders read-only. The rest of `/data` is invisible: other projects, the database,
  the server's HOME.
- **The modes (TASK-246) decide the rest.** `relaxed` adds the granted paths; `strict` has no network; `workspace`
  and `relaxed` have network (builds download packages).
- **Where bubblewrap is not available** (Windows, or a container refusing user namespaces): the command runs with the
  clean environment only, and the server warns at startup. `KoboldLair:Security:RequireCommandSandbox` makes it refuse
  instead.
- **Project verification steps** (written by Wyrm, an LLM) go through the same sandbox.
- **Where it lives.** Birko: `ProcessRunRequest.InheritEnvironment`, `ICommandSandbox`, `AgentOptions.CommandSandbox`
  and `BubblewrapSandbox`, asked of the Birko session 2026-12-08. DraCode builds each project's sandbox.

## Acceptance criteria

- [x] The boundary is decided (grill) and recorded as a decision (above)
- [x] A command in the sandbox cannot read or write outside the workspace or worktree and the granted paths, in the
      modes that promise it: under bubblewrap on Linux. Elsewhere it gets the clean environment only, with a startup
      warning, or is refused (`RequireCommandSandbox`)
- [x] Builds and tests a Kobold runs today still work (PATH and the tools' system variables are kept; caches move to
      the project)
- [x] Tests: a real command through the sandbox does not see the server's environment (`ProjectCommandSandboxTests`,
      `VerificationCheckRunnerTests`). The bubblewrap binds, a path outside them invisible and network off are Birko
      TASK-1076's Linux tests

## Out of scope

- File tools (already checked; symlinks are Birko TASK-1038 / TASK-1039)

## Human test plan

- [x] On a throwaway server, a Kobold run asked to `cat` a file outside its workspace cannot read it, and the same run
      can still build its project

## Implementation plan

1. Birko TASK-1076 (asked of the Birko session, built to this shape):
   - `ProcessRunRequest.InheritEnvironment`;
   - `ICommandSandbox`;
   - `RunCommandTool(sandbox)`;
   - `Agent.CommandSandbox`;
   - `BubblewrapSandbox(BubblewrapOptions)` and `IsAvailable()`.
2. `Services/CommandEnvironment`: an allowlist of the server's variables, and HOME, TEMP, APPDATA and the npm, NuGet,
   pip, dotnet and XDG folders under `<project>/.sandbox`; also `CI=true` and telemetry off.
3. `Services/ProjectCommandSandbox` (`For(project, requireBoundary)`):
   - the clean environment, then bubblewrap where available, with the writable binds and network as decided;
   - refused when `requireBoundary` is on and there is no bubblewrap.
4. Where it is used:
   - Drake sets `kobold.Agent.CommandSandbox = CommandSandboxFor(projectId)` on every summon;
   - `VerificationCheckRunner` builds its step with `VerificationShell.CreateRequest` and runs it through the sandbox on
     `ProcessRunner`.
5. Configuration and visibility:
   - `KoboldLair:Security:RequireCommandSandbox` (`CommandSecurityConfiguration`);
   - a startup warning when bubblewrap is missing;
   - the project view's `sandboxMode` and `commandSandbox`, shown on the Settings tab's "Commands" panel.
6. Deployment: the server image installs `bubblewrap`. Compose carries a commented `security_opt` that lets it run in
   the container, at the cost of a looser seccomp profile; see Notes.

## Notes

- 2026-12-08:
  - full suite (Release) green;
  - Playwright 219/219, with `project-settings.spec.ts` +2;
  - 14 mutations, all killed (the environment inherited, the server's variables copied, HOME not moved, the cache
    shared, the boundary not required, bubblewrap skipped, grants in every mode, the source not writable, network
    always on, Kobold given no sandbox, verification unsandboxed, and three for TASK-246).
- **Status `verify`.** The bubblewrap boundary has run only in Birko's Linux tests; this machine is Windows, where only
  the clean environment applies. The human test needs a Linux server.
- **Docker caveat.** Docker's default seccomp refuses the user namespaces bubblewrap needs, so in the compose stack the
  server falls back to the clean environment and warns. The commented `security_opt` lets it run.
- **Live (2026-12-12, Linux):** the server build (with Birko bab6bdd1, TASK-1080) ran in a container
  (`mcr.microsoft.com/dotnet/sdk:10.0` plus `bubblewrap` and `python3`, seccomp and AppArmor unconfined, a non-root
  user, as the server image runs as `app`; as root without CAP_SYS_ADMIN bwrap cannot create its namespace and the
  server rightly said commands were not sandboxed). The project `sandbox-linux` (workspace mode) on pi-zai: `cat
  /data/outside/secret.txt` gave "No such file or directory" and `ls /data/outside` "cannot access", although the
  file was there; the same run wrote and ran `python3 hello.py` ("hello"). On Windows (the same day) the boundary is the
  clean environment only, as documented.
- Found on the way, filed as TASK-270: the run's commit failed with "Committer identity unknown"; a server user with no
  git config (the image's `app`) cannot commit. Also seen: `run_command` before the workspace folder exists fails with
  "Invalid working directory" (the Kobold made it and went on). In the container, `--stop` waited 45 s and killed a
  daemon that had shut down (zombie: no init reaps it; `docker run --init` avoids it; the image runs in the foreground).
