---
id: TASK-281
parent: STORY-058
feature: null
status: done
priority: P1
assignee: agent
picked-by: fix-next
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

- [x] `WyrmAgent` holds `select_agent` only (read-only file tools only if a test shows the choice needs them)
- [x] A test fails if `WyrmAgent`'s tools include any tool that writes a file or runs a command
- [x] Whether the delegator ran with a command sandbox before this change is stated in the task's notes

## Out of scope

- The process-wide result of `select_agent` (TASK-298)
- Other agents' tool sets: Wyvern, the planner, the checkers and the answer agents already declare theirs

## Human test plan

N/A — fully covered by automated tests.

## Notes

**Sandbox before this change (criterion 3): none.** `WyrmService.RunWyrmAsync` builds `AgentOptions` with
`WorkingDirectory = <server cwd>/workspace` and `KoboldLairAgentFactory.Create(..., "wyrm")` sets no
`CommandSandbox` (only Drake sets one, on a Kobold, TASK-245). So the delegator's `run_command` ran unsandboxed, in the
server process's environment (its variables and secrets), from task text sent over `/wyvern` by any authenticated
caller (any caller with sign-in off on loopback). The delegator is reached only from `/wyvern`'s task command: nothing
in Drake calls `WyrmRunner`.

## Implementation plan

Written inline by `/fix-next` (step 3b; trigger: three acceptance criteria), no grill.

1. `WyrmAgent.CreateTools` returns `[new SelectAgentTool(...)]` instead of `base.CreateTools()` plus it. The choice is
   made from the task text alone: its only caller (`WyrmService` → `WyrmRunner.GetRecommendationAsync`) runs it in the
   server's own `workspace/` folder, not a project, so no read tool would show it anything useful.
2. Drop `Working directory: {WorkingDirectory}` from its prompt: with no file or shell tool the convention does not ask
   for it, and it named a folder the agent can no longer touch.
3. Tests in `DraCode.KoboldLair.Tests/Agents/WyrmDelegatorToolsTests.cs`: the tool names are exactly `select_agent`, and
   no tool is a write, edit, append or command tool.

## Outcome

The Wyrm delegator, whose only job is to pick an agent type for a task, now holds the `select_agent` tool and nothing
else. Before, it inherited Birko's default tool set, so text sent to `/wyvern` as a task could make it write files and
run commands in the server's own folder and environment, with no command sandbox.

- **Proof (step 6):** with the fix reverted, 3 of 3 new tests fail (`The_delegator_holds_select_agent_only`,
  `The_delegator_holds_no_tool_that_writes_a_file_or_runs_a_command`, `The_delegator_select_agent_is_KoboldLairs`).
  `WyvernQuestionsTests.Wyrm_still_cannot_ask_a_person` passes either way: a contract pin, not evidence.
- **Judgement calls:** no read-only tools either. The criterion allowed them if a test showed the choice needs them; it
  does not — the only caller runs the delegator outside any project, so there is nothing to read. Giving it the
  project's sandbox instead was rejected: a sandboxed command is still a command the role never needs.
- **Flagged, not fixed:** the delegator's prompt says Drake invokes it, which nothing does → TASK-313 (spawned at the close). The process-wide `select_agent` result stays TASK-298's. No spec layer exists
  (`docs/specs/` absent), so nothing was respecced. `CLAUDE.md`'s note on the delegator now names its real caller and its one tool.

## Progress log

- step 2 — picked; ranked above TASK-291 because a model asked only to choose an agent type can write files and run commands from text a person or model wrote (key 1: a capability its role does not grant, possibly outside the command sandbox; key 2: reachable from untrusted input), while TASK-291's silent data loss needs a crash mid-write; also one-place fix (key 4). Key 6 not reached
- step 3 — verified: held, and worse than filed: the delegator had no command sandbox (see Notes); reached only from `/wyvern`'s task command
- step 3b — planned inline (three acceptance criteria); no grill, nobody present
- step 4 — layer: local (KoboldLair's agent chose Birko's default set; Birko's default is right for a general agent)
- step 5 — fix in DraCode.KoboldLair/Agents/WyrmAgent.cs; tests in DraCode.KoboldLair.Tests/Agents/WyrmDelegatorToolsTests.cs; suite 1501/1501 green
- step 6 — reverted fix: 3/3 failed; fix-dependent = The_delegator_holds_select_agent_only, The_delegator_holds_no_tool_that_writes_a_file_or_runs_a_command, The_delegator_select_agent_is_KoboldLairs; contract pins = WyvernQuestionsTests.Wyrm_still_cannot_ask_a_person (passes either way)
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
