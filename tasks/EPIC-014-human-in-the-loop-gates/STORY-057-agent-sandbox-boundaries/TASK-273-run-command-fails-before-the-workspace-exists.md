---
id: TASK-273
parent: STORY-057
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-055]
pr: null
github-issue: null
jira-key: null
---

# run_command fails before the workspace folder exists

## Context

Seen in TASK-245's Linux live run (2026-12-12, noted there without a task) and again in TASK-028's on 2026-12-14
(project `coherence-5`): the first step of a new project's first task ran `run_command pip install pyyaml` and got
"Error: running command failed: Invalid working directory"; `list_files` in the same turn got "Directory not found:
.". The project's `workspace/` folder does not exist until something writes a file into it.

Mechanism: Birko's `RunCommandTool.ExecuteAsync` (`Birko.AI/Tools/RunCommandTool.cs`) throws "Invalid working
directory" when the agent's working directory does not exist; Drake hands the Kobold `workspace/` (or a feature
worktree's `workspace/`) without creating it. A step that writes a file first works, because `write_file` creates the
folders; a step that starts with a command or a listing fails.

Effect: a wasted turn at best (on 2026-12-12 the Kobold made the folder and went on); on 2026-12-14 the failed step
was then auto-completed (TASK-272), so a dependency the plan believed installed never was.

## Acceptance criteria

- [x] Before a Kobold runs, its working directory exists (created by Drake / the Kobold's setup, in the project's
      own folder or the feature worktree; never outside the paths the sandbox allows).
- [x] The first `run_command` and `list_files` of a new project's first task succeed.
- [x] A regression test: summoning a Kobold for a project whose `workspace/` is missing leaves the folder in place;
      it fails on the code before the fix.

## Out of scope

- Changing Birko's `RunCommandTool` to create folders: the tool rightly refuses a directory that is not there.
- Auto-advance completing the failed step: TASK-272.

## Human test plan

- [x] A new project whose first step runs a command (as `coherence-5`): no "Invalid working directory" in the log.
  - **Passed 2026-12-14:** project `workspace-first` in the Linux container (bubblewrap on). Its first step ran
    `run_command python --version` ("Python 3.12.3") and its second `list_files` on the workspace, both before any file
    was written; no "Invalid working directory" or "Directory not found" after the restart.

## Implementation plan

1. `Drake.SummonKoboldAsync`: after `ResolveWorkspacePath()`, create the resolved folder when it is the project's own
   `workspace/` (`Directory.CreateDirectory`, idempotent). An imported project's `SourcePath` is returned only when it
   exists, so nothing outside the project folder is created. The feature-worktree path already creates its
   `workspace/` (`Drake.cs` ~2130) and stays as it is.
2. Regression test beside `DrakeProjectAnalysisTests`' summon: a project whose `workspace/` is missing has it after
   `SummonKoboldAsync`, and the Kobold's working directory is that folder. Prove it fails without step 1.
3. Live check (human test plan): a new project whose first step runs a command, in the Linux container as
   `coherence-5`; no "Invalid working directory".

## Notes

- 2026-12-14: the fix and its test (`DrakeProjectAnalysisTests`), which failed on the old code; full suite
  1464/1464. Live run passed (above).
