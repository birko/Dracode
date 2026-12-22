---
id: TASK-312
parent: STORY-061
feature: null
status: done
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-44]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# A Kobold cannot read part of a file, delete or move one, and run_command's split arguments trip small models

## Context

**Rescoped 2026-12-22 (fix-next step 3).** Every Birko.AI gap below was fixed in Birko (TASK-1100, TASK-1101..1104;
on Birko main), and a Kobold holds the new tools with nothing changed here (`Agent.CreateTools`; a Kobold drops only
`ask_user` and `display_text`). Two items remain in KoboldLair: `update_plan_step` and `reflect` still repeat their
schemas in their descriptions, and nothing here pins that a Kobold gets the new tools or that its `command_line` runs
in the project's command sandbox (TASK-245), which `ProjectCommandSandbox.Prepare` applies to any request, the shell
one included. The criteria below say so.

A Kobold on a plan run holds 12 tools (13 with `modify_plan`): Birko's nine defaults plus `update_plan_step`,
`reflect` and `ask_human`. Gaps and rough edges the review found, all in Birko.AI's tools
(`C:\Source\Birko\Framework\Birko.AI\Tools`):

- `read_file` has no line range, so a large file is all or nothing (see TASK-296);
- there is no tool to delete or move a file; a Kobold uses `run_command` with shell commands that differ by OS;
- `run_command` takes `command` and `arguments` separately and runs without a shell, which small models get wrong
  (a whole command line in `command`);
- `write_file` answers an existing file with "Warning: … exists", which is not counted as a tool error;
- `edit_file` returns up to 8,000 characters of the file on each miss;
- `update_plan_step` and `reflect` repeat their schema in their descriptions.

The fix is in Birko.Framework; file its task in that tree when this one is picked.

## Acceptance criteria

Birko's half (Birko TASK-1100 for `read_file` and `write_file`, TASK-1101..1104 at 20e07f6c for the rest, each with tests
in Birko.AI.Tests):

- [x] `read_file` takes an optional line range and says how many lines the file has (`offset` / `limit`, TASK-1100)
- [x] A Kobold can delete and move a file inside its workspace through a tool, under the same path checks
  (`delete_file` / `move_file`, in Birko's default set)
- [x] `run_command` given a whole command line in `command` either runs it or answers with exactly how to call it
  (`command_line`, run through the shell)
- [x] The `write_file` warning and the `edit_file` miss are short and say what to do next
- [x] Each change has a test in the tool's own suite

KoboldLair's half (rescoped at step 3, below):

- [x] A test pins that a Kobold is offered `delete_file` and `move_file`, that they act inside its workspace and refuse
  a path outside it, and that `run_command` offers `command_line`
- [x] A Kobold's `command_line` runs in its project's command sandbox: the clean environment, none of the server's
  variables (a test runs a real line through `ProjectCommandSandbox`)
- [x] `update_plan_step` and `reflect` describe what they are for and leave their arguments to their schemas; a test
  fails when a description names one of its schema's arguments
- [x] CLAUDE.md's tool lists name the tools a Kobold now holds

## Out of scope

- A git-diff tool or a build/test tool with trimmed output: propose them as their own tasks if still wanted
- Removing `ask_user` and `display_text` from server runs (TASK-300)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `UpdatePlanStepTool.Description` and `ReflectionTool.Description`: what the tool is for and when to call it, in two
   or three sentences; the argument lists go (the schemas already carry each argument, its enum and its meaning).
2. Tests (`KoboldFileToolsTests`): a Kobold built as Drake builds one (`CodingAgent`, `Kobold`) holds `delete_file`,
   `move_file` and `run_command` with `command_line`; `delete_file` / `move_file` act inside the workspace and refuse a
   path outside it; a `command_line` through `ProjectCommandSandbox` (set as Drake sets `Agent.CommandSandbox`) runs two
   commands joined with `&&` and does not see a server variable; neither tool description names a schema argument.
3. CLAUDE.md: "Built-in Tools" lists Birko's eleven defaults (with `edit_file`, `append_to_file`, `delete_file`,
   `move_file` and `command_line`), and what a Kobold drops (`ask_user`, `display_text`).
4. Prove: the description test fails with the old descriptions; the sandbox test fails with the sandbox not applied.

## Outcome

**What was wrong.** A Kobold could not read part of a file, delete or move one without OS-specific shell commands, or
run a whole command line, and two of its own tools spelled out their arguments a second time in their descriptions.
Every Birko.AI gap was fixed upstream (Birko TASK-1100, TASK-1101..1104), and a Kobold picks those tools up from Birko's
default set unchanged. What this task did here: `update_plan_step` and `reflect` now say in one or two sentences what
they are for and leave their arguments to their schemas; a second copy is one
to keep in step, and `KoboldFileToolsTests` pins what a Kobold gets.

**Proof (mutations, each restored and checked with `cmp`; 19 tests in the three suites):**
- old descriptions back: 1/19 failed, `Update_plan_step_and_reflect_leave_their_arguments_to_their_schemas`;
- `ProjectCommandSandbox.Prepare` inheriting the server's environment: 4/19, `A_shell_line_runs_in_the_projects_command_sandbox`
  and three existing `ProjectCommandSandboxTests`;
- a Kobold dropping `delete_file`: 2/19, `A_Kobold_is_offered_delete_file_move_file_and_a_shell_line` and
  `Delete_and_move_act_inside_the_workspace_and_refuse_a_path_outside_it`.
- Contract pin, not evidence of this change: the refusal half of the delete/move test passes whatever KoboldLair does,
  since the path checks are Birko's (its own suite proves them); it pins that a Kobold's workspace is what they check.

**Judgement calls.** No KoboldLair wrapper or prompt line for the new tools: their descriptions live on the tools
(the CLAUDE.md prompt convention), and a prompt naming them would be a second copy. The sandbox test runs a real line
through `cmd /d /s /c` on Windows and `/bin/sh -c` elsewhere with bubblewrap off; under bubblewrap the shell is just
another program inside it, which `ProjectCommandSandboxTests` already covers.

**Flagged, not fixed.** Nothing new. `docs/Kobold-System.md`'s `reflect` parameter table still lists the arguments,
as reference documentation, which is correct.

## Progress log

- step 2 — picked; ranked above TASK-330 because a Kobold without delete/move tools and tripping on run_command's split arguments fails real steps (wrong results), while TASK-330 is one stray line of guidance (P3); TASK-307/310/311 are refactors with no failure mode. Its Birko half (TASK-1101..1104, 20e07f6c) is on Birko main
- step 3 — verified: rescoped: the Birko.AI gaps are fixed upstream (TASK-1100, 1101..1104); left here: the two tool descriptions repeating their schemas, and pins for the new tools and command_line under the project sandbox
- step 3b — planned inline (more than one file, 9 criteria): descriptions, KoboldFileToolsTests, CLAUDE.md
- step 4 — layer: local (the Birko half already landed upstream)
- step 5 — fix in UpdatePlanStepTool.cs, ReflectionTool.cs, CLAUDE.md; tests in KoboldFileToolsTests.cs; related suites 66/66 green; full suite 1725/1725
- step 6 — reverted fix: descriptions 1/19 failed, sandbox environment 4/19, delete_file dropped 2/19; fix-dependent = the four KoboldFileToolsTests; contract pins = the refusal half of the delete/move test
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
