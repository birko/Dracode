---
id: TASK-312
parent: STORY-061
feature: null
status: in-progress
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

- [ ] `read_file` takes an optional line range and says how many lines the file has
- [ ] A Kobold can delete and move a file inside its workspace through a tool, under the same path checks
- [ ] `run_command` given a whole command line in `command` either runs it or answers with exactly how to call it
- [ ] The `write_file` warning and the `edit_file` miss are short and say what to do next
- [ ] Each change has a test in the tool's own suite

## Out of scope

- A git-diff tool or a build/test tool with trimmed output: propose them as their own tasks if still wanted
- Removing `ask_user` and `display_text` from server runs (TASK-300)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-312` — leave empty until then._

## Progress log

- step 2 — picked; ranked above TASK-330 because a Kobold without delete/move tools and tripping on run_command's split arguments fails real steps (wrong results), while TASK-330 is one stray line of guidance (P3); TASK-307/310/311 are refactors with no failure mode. Its Birko half (TASK-1101..1104, 20e07f6c) is on Birko main
