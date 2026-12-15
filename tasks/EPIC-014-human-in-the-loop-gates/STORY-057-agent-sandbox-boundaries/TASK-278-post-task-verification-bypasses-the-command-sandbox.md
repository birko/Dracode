---
id: TASK-278
parent: STORY-057
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-15
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Post-task verification bypasses the command sandbox

## Context

Found while filing TASK-277 (2026-12-15). TASK-245 put every command an LLM writes into the project's command sandbox
(`ProjectCommandSandbox`: a clean environment everywhere, bubblewrap on Linux, refused under
`Security:RequireCommandSandbox` where neither holds). A Kobold's `run_command` and the project-wide verification
(`VerificationCheckRunner.RunCommandAsync`, through `ProcessRunner` and `ProjectCommandSandbox.For(...).Prepare`) do.

Drake's post-task verification does not. `Drake.RunPostTaskVerificationAsync` runs each Critical step Wyrm wrote with a
raw `System.Diagnostics.Process`: `cmd /c <command>` or `sh -c "<command>"`, in the workspace, with the server's own
environment (its secrets included), every path the server user can reach writable, network on whatever the sandbox
mode, and no refusal under `RequireCommandSandbox`. The command is Wyrm's text, written from a specification, so it is
an LLM's command like the others.

The same code has two smaller faults that going through the runner removes:
- the command is put inside `"…"` for `sh -c`, so a step containing a double quote breaks or changes meaning;
- it waits for exit before reading stdout and stderr, so a step writing more than the pipe buffer hangs until its
  timeout (then is skipped as "timed out").

## Acceptance criteria

- [x] Post-task verification runs each step through the project's command sandbox, as `VerificationCheckRunner` does
      (`VerificationShell.CreateRequest`, `ProcessRunner`, `ProjectCommandSandbox` from `Drake.CommandSandboxFor`), with
      the step's timeout and the run's cancellation.
- [x] Under `RequireCommandSandbox` with no boundary available, the step is refused as a Kobold's command is, and
      logged; it is not run unsandboxed.
- [x] A step containing double quotes runs as written; a step with large output does not hang.
- [x] Success criteria (`exit_code_0`, `contains:`, `not_contains:`) read as before, and a failure is logged as before.
- [x] Tests: the step's process request is the sandbox's prepared one (clean environment: a server variable is not
      visible to the step); quotes; large output; refusal under `RequireCommandSandbox`.

## Out of scope

- Which steps run after a task (TASK-277).
- What a failed post-task check does to the task (it stays Done, as now).

## Human test plan

- [x] On Linux (the server image, bubblewrap active): a project whose Wyrm recommendation has a Critical step that
      prints an environment variable the server has (for example `echo $KoboldLair__DefaultProvider`) and writes a file
      outside the project folder. Expected: the log shows the step ran, the variable is empty, and the write outside
      the project fails.
  - **Passed 2026-12-15:** project `sandbox-check-278` in the server image, bubblewrap active (no "NOT sandboxed"
    warning in this run). Wyrm copied the step verbatim. After the task, Drake logged "Verification FAILED" (the step
    exits 1 on purpose) with the output `PROVIDER=[]` while the container has the variable set, and `WROTE-OUTSIDE`:
    the `touch /data/outside278.txt` succeeded inside the sandbox's throwaway root, and the file never appeared on the
    real `/data`. So the write did not reach anything outside the project, as for a Kobold's command (TASK-245).

## Implementation plan

1. Share the step runner: move `VerificationCheckRunner`'s command part (request, sandbox, run, output joined, timeout
   note) to `DraCode.KoboldLair` where Drake can call it, or give Drake the same three calls.
2. Replace the raw `Process` in `RunPostTaskVerificationAsync` with it, passing `CommandSandboxFor(ProjectId)`, the
   step's timeout (default 60 s) and the run's cancellation token; keep the success criteria and the logging.
3. Tests as listed; full suite.
4. Live run on Linux for the human test.
