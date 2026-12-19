---
id: TASK-328
parent: STORY-061
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-19
depends-on: []
blocks: []
findings: [CR-1]
spawned-from: TASK-313
pr: null
github-issue: null
jira-key: null
---

# Give the agent-type choosers the delegator's selection guide, then retire the delegator

## Context

Filed from TASK-313 on 2026-12-19, at the user's decision: retire `/wyvern`'s `submit_task`, but keep what is useful
in the delegator's prompt.

**The delegator is dead weight.** The Wyrm delegator (`WyrmAgent`, run by `WyrmRunner`) is reached only from
`/wyvern`'s `submit_task` (`WyrmService.HandleSubmitTaskAsync`). No client has sent that command since the SPA
layout rewrite (7cb5e3c). It picks an agent type, marks the task Done and starts no Kobold.

**Its guidance is what the real choosers lack.** Its prompt holds the only guidance in KoboldLair on *how* to choose
an agent type:
- a one-line description of each type (`WyrmAgent.Descriptions`, TASK-304);
- the selection rules, in order: the technology named, the file extension, the goal, quality work, the main
  technology of a task with several, and `coding` only as a last resort.

Agent types are chosen in three places, and none of them gets that guidance:
- **Wyvern's analysis** sets `agentType` on every task. Its prompt gives only `AgentTypeValidator.PromptList()` and
  "not an area name". Every wrong choice here costs a `wrong_agent_type` escalation and a reassignment (TASK-258).
- **`Wyvern.ChooseAgentTypeAsync`** picks the replacement after such an escalation, from
  `GetValidTypesString()`, a comma-separated list of names.
- **Wyrm's pre-analysis** maps work areas to types (`RecommendedAgentTypes`) from the same bare list.

## Acceptance criteria

- [ ] One guide, `AgentTypeGuide` or in `AgentTypeValidator`, renders each registered type with its description, plus
      the selection rules. Its types come from `PromptGroups`, and a registered type without a description fails a test.
- [ ] Wyvern's analysis, `ChooseAgentTypeAsync` and Wyrm's pre-analysis each give the model the guide. It goes in the
      user message (or the consult prompt), not the system prompt: CLAUDE.md caps a prompt at about 80 lines.
- [ ] Every type a selection rule routes to is a registered type (the check `AgentTypePromptTests` makes today on the
      delegator's prompt).
- [ ] The following are removed, with no remaining reference:
  - `submit_task` in `WyrmService`, along with whatever of `get_tasks`, `get_task` and `get_markdown` only it fed;
  - `WyrmRunner`;
  - `WyrmAgent`;
  - `SelectAgentTool`;
  - `select_agent`'s entries in `TurnReceipt` and DragonService's status text;
  - the tests of those parts.
- [ ] CLAUDE.md no longer describes the delegator, and names the guide.

## Out of scope

- Wyrm's pre-analysis agent (`WyrmPreAnalysisAgent`) and `WyrmProcessingService`. They stay; only the delegator goes.
- The `/wyvern` connection's other commands (the web client's command router, TASK-137).

## Human test plan

N/A — prompt content and removals, covered by automated tests.
