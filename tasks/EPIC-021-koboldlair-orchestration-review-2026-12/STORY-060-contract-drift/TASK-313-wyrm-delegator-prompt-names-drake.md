---
id: TASK-313
parent: STORY-060
feature: null
status: done
priority: P3
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-1]
pr: 237
github-issue: null
jira-key: null
picked-by: fix-next
---

# The Wyrm delegator's prompt says Drake invokes it; only `/wyvern`'s task command does

## Context

Found by the close review of TASK-281. `WyrmAgent`'s prompt opens "You are invoked by **Drake** (the supervisor) when a
task is ready to be assigned" and draws `Drake → You → Kobold`. Nothing in Drake calls `WyrmRunner`: the only caller is
`WyrmService.RunWyrmAsync` (`/wyvern`'s task command), which runs the delegator outside any project and stops at the
recommendation; no Kobold is summoned from it. Drake's own agent-type choice goes through Wyvern
(`Wyvern.ChooseAgentTypeAsync`, TASK-258). The prompt tells the model a pipeline position it does not have.

## Acceptance criteria

- [x] `WyrmAgent`'s prompt describes its real caller and what happens to its choice
- [x] Whether `/wyvern`'s task command (and so `WyrmRunner`) is still wanted is stated; if not, the follow-up is filed

**Re-verified 2026-12-19.** The finding holds, and the prompt's last line is also wrong. Nothing in Drake calls
`WyrmRunner`. `WyrmService.RunWyrmAsync` (`submit_task`) gets the recommendation, sets the task Working and then
Done at once, and starts no Kobold. So "The selected Kobold receives the task, spec context, …" was false as well.
No client sends `submit_task`: none has since the SPA layout rewrite (7cb5e3c).

**Decision (the user, 2026-12-19): retire it,** keeping the useful parts of the delegator's prompt. Its per-type
descriptions and selection rules go to the places that really choose agent types: Wyvern's analysis,
`ChooseAgentTypeAsync` and Wyrm's pre-analysis. The delegator is then removed. Both are in TASK-328.

## Out of scope

- The agent-type list typed into the prompt (TASK-304)
- The delegator's tools (TASK-281)

## Human test plan

N/A — a prompt text change; the agent's tool set and selection are covered by automated tests.

## Implementation plan

1. Rewrite the role section of `WyrmAgent`'s prompt: a person sends one task over /wyvern, outside any project;
   recommend an agent type; nothing is started from it. Drop the "selected Kobold receives" line.
2. Add `AgentTypePromptTests.The_delegator_is_not_told_a_pipeline_position_it_does_not_have`.
3. Ask the user whether `submit_task` is still wanted; file the follow-up the answer calls for.

## Outcome

**The fix.** The delegator's prompt now states its real caller and what happens to its choice. A person sends one
task over `/wyvern`, outside any project. The delegator recommends an agent type, and no agent is started from it.
The old prompt said "invoked by **Drake**", drew `Drake → You → Kobold`, and ended "The selected Kobold receives
the task…". All three were false: the only caller is `submit_task`, which marks the task Done as soon as a type is
chosen.

**Decision.** The user decided to retire `submit_task` and keep the useful parts of the prompt. While checking for
reuse, I found that agent types are chosen in three places, and none of them gets any guidance on how to choose:
- Wyvern's analysis, which sets every task's `agentType`;
- `Wyvern.ChooseAgentTypeAsync`;
- Wyrm's pre-analysis.

TASK-328 (P2, STORY-061) gives those three the delegator's descriptions and selection rules, then removes
`submit_task`, `WyrmRunner`, `WyrmAgent` and `select_agent`.

**Proof (step 6).** Restoring main's `WyrmAgent.cs` made 1 of 6 tests fail:
`The_delegator_is_not_told_a_pipeline_position_it_does_not_have`. The other five are TASK-304's agent-type list
tests. They do not depend on this fix, so they are contract pins here, not evidence for it.

**Judgement calls.** I fixed the prompt even though the code is being retired. It ships until TASK-328 lands, and a
prompt telling the model a wrong pipeline position is the defect this task was filed for.

**Flagged, not fixed.** The removal and the guide, as TASK-328.

## Progress log

- step 2 — picked; next in rank (the only open contract-drift task; STORY-061's tasks are reuse, below drift)
- step 3 — verified: held, and the prompt's last line is also false (no Kobold receives the task; submit_task marks it Done)
- step 3b — not planned up front: one prompt and one test; the plan was written after the decision
- step 4 — layer: local
- step 5 — fix in DraCode.KoboldLair/Agents/WyrmAgent.cs; test in DraCode.KoboldLair.Tests/Agents/AgentTypePromptTests.cs; 6/6 green; full suite 1688/1689, the one failure PublicAccessTests' open-access guard (TASK-315's known flake), 37/37 rerun alone
- step 5 — decision asked: the user retires submit_task and keeps the guidance → spawned TASK-328
- step 6 — reverted fix: 1/6 failed; fix-dependent = The_delegator_is_not_told_a_pipeline_position_it_does_not_have; contract pins = TASK-304's five
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
