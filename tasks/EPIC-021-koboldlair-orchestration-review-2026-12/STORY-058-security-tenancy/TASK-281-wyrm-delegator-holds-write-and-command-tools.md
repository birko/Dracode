---
id: TASK-281
parent: STORY-058
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-1]
pr: null
github-issue: null
jira-key: null
---

# The Wyrm delegator, which only chooses an agent type, holds file-writing and command tools

## Context

`WyrmAgent` (`DraCode.KoboldLair/Agents/WyrmAgent.cs`) is the task delegator: it reads a task and calls
`select_agent` once. Its `CreateTools` starts from `base.CreateTools()`, and Birko's `Agent.CreateTools`
(`Birko.AI/Agents/Agent.cs:80`) returns the full default set: `list_files`, `read_file`, `write_file`, `edit_file`,
`append_to_file`, `search_code`, `run_command`, `display_text`, `ask_user`. So a model asked only to pick a type can
write files and run commands in its working directory, for up to 8 turns (`WyrmRunner.GetRecommendationAsync`).

Not checked in the review: whether this agent is given the project's command sandbox as a Kobold is
(`Kobold.Agent.CommandSandbox`, TASK-245). Check it first; without one, its `run_command` runs unsandboxed.

## Acceptance criteria

- [ ] `WyrmAgent` holds `select_agent` only (read-only file tools only if a test shows the choice needs them)
- [ ] A test fails if `WyrmAgent`'s tools include any tool that writes a file or runs a command
- [ ] Whether the delegator ran with a command sandbox before this change is stated in the task's notes

## Out of scope

- The process-wide result of `select_agent` (TASK-298)
- Other agents' tool sets: Wyvern, the planner, the checkers and the answer agents already declare theirs

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-281` — leave empty until then._
