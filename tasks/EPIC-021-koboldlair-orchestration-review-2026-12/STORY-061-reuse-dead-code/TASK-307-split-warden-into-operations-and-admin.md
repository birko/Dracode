---
id: TASK-307
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-39]
pr: null
github-issue: null
jira-key: null
---

# Warden holds about 33 tools while its prompt says about 20; split it into operations and administration

## Context

`WardenAgent` (`Agents/SubAgents/WardenAgent.cs`) creates 11 tools unconditionally and up to 22 more, most of them
switching on an `action` argument. Its prompt says "You have ~20 tools". Its constructor takes 40 parameters. For
the models this runs on, that many tools makes a wrong pick likelier, and every delegation pays for all the
schemas.

A split the tool list suggests:

- **operations**: task details, progress, retry (task, analysis, verification), cancel task, priority, batch
  operations, pending decisions, execution control, agent status, workspace, notifications, verification report;
- **administration**: agent configuration and limits, user settings (providers), external paths, cost report,
  lifecycle layer, decision gate, preview, delete and reset project.

Dragon's prompt and `delegate_to_council` name the council members, and `TurnReceipt`'s tables classify every
council tool (a test fails until a new tool is added there).

## Acceptance criteria

- [x] Two council members replace Warden, each with a prompt that names its real tools; no tool is in both
- [x] Dragon's prompt and the delegation tool route to them; a request spanning both is delegated twice
- [x] `TurnReceipt` still classifies every tool, and its test passes
- [x] The existing Warden tests pass against whichever member now owns each tool

## Out of scope

- Splitting the action-switch tools themselves
- Sage, Seeker and Sentinel

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. A new `KeeperAgent` (council member `keeper`) takes the administration tools and their constructor arguments;
   `WardenAgent` keeps the operations tools, its constructor losing the rest. Each prompt lists its own tools by name.
2. `DragonService` builds both, with callbacks, receipt hooks and the delegation switch; `DelegateToCouncilTool`
   accepts `keeper`; Dragon's prompt names Keeper and says a request spanning both is delegated twice.
3. Tests: `CouncilSplitTests`; the cost-report test moves to Keeper; `TurnReceiptTests` includes Keeper.
4. CLAUDE.md and the code comments that named Warden for a moved tool.

## Outcome

Warden is split in two council members. **Warden** keeps the work going on in projects (19 tools: agent status,
progress, task details, analysis, workspace, retries, batch operations, priority, cancel task, pause, resume, suspend,
cancel project, pending decisions, notifications, verification). **Keeper** 🗝️ takes how projects and the server are
set up (9 tools: agent configuration and limits, user settings, external paths, cost report, lifecycle layer, decision
gate, preview, reset and delete project). No tool is in both. Each prompt lists its own tools, and the "~20 tools"
line is gone. Warden's constructor went from 40 parameters to 25; Keeper's has 17.

Dragon's prompt names Keeper and tells it to delegate a request spanning both twice; `delegate_to_council` accepts
`keeper` and describes each member's part. The server builds Keeper beside Warden with its own tracked provider
(`keeper`), message callbacks and receipt hooks.

**Proof (step 6), each mutation restored and checked with `cmp`, over the 15 council, receipt and delegation tests:**
- Warden holding an administration tool again: 1/15 failed (`Warden_holds_the_operations_and_Keeper_the_administration_with_no_tool_in_both`);
- Warden's prompt naming a Keeper tool: 1/15 (`Each_prompt_names_its_own_tools_and_none_of_the_others`);
- the delegation tool refusing `keeper`: 1/15 (`Dragon_delegates_to_Keeper_and_names_it_beside_Warden`);
- Dragon's prompt not naming Keeper: 1/15 (the same test).
Contract pins, not evidence: `TurnReceiptTests.Every_tool_Dragon_and_its_council_have_is_classified` (every moved tool
was already classified), `KeeperCostReportToolTests`, `PendingDecisionsToolTests`.

**Judgement calls.**
- Warden kept its name for the operations half rather than both halves being renamed: that is what Dragon's prompt,
  the docs and users already ask Warden for (failures, retries, decisions), so only the settings move.
- `view_analysis` went to operations (it shows Wyvern's analysis of the work) though the task's list did not place it;
  `skip_verification` and `cancel_project` with their groups (verification, execution control).
- Keeper is a new council name the user had not chosen; it fits the council's names and is one word in the
  delegation enum, so renaming it later is a small change.

## Human test plan

## Progress log

- step 2 — picked; ranked above TASK-311 and TASK-310 on key 4 (self-containment): all three are refactors with no failure mode, and 307's split is already named in its Context, while 311 leaves open whether the basic plan path is deleted and 310 is the largest (5,167 lines)
- step 3 — verified: held; WardenAgent creates 11 tools and up to 22 more under a prompt saying ~20, with a 40-parameter constructor
- step 3b — planned: inline (several files, 4 criteria); plan in the task
- step 4 — layer: local
- step 5 — fix in Agents/SubAgents/KeeperAgent.cs (new), WardenAgent.cs, Agents/Tools/DelegateToCouncilTool.cs, Agents/DragonAgent.cs, Server/Services/DragonService.cs; tests in Agents/CouncilSplitTests.cs (new), KeeperCostReportToolTests.cs (moved), TurnReceiptTests.cs; 15/15 green
- step 6 — mutations: Warden holding an admin tool 1/15, Warden's prompt naming a Keeper tool 1/15, keeper refused 1/15, Dragon's prompt without Keeper 1/15; contract pins = TurnReceipt classification, KeeperCostReportToolTests, PendingDecisionsToolTests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
