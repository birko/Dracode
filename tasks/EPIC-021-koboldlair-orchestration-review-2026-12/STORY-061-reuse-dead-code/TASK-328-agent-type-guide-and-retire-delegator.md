---
id: TASK-328
parent: STORY-061
feature: null
status: done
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
picked-by: fix-next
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

- [x] One guide, `AgentTypeGuide` or in `AgentTypeValidator`, renders each registered type with its description, plus
      the selection rules. Its types come from `PromptGroups`, and a registered type without a description fails a test.
- [x] Wyvern's analysis, `ChooseAgentTypeAsync` and Wyrm's pre-analysis each give the model the guide. It goes in the
      user message (or the consult prompt), not the system prompt: CLAUDE.md caps a prompt at about 80 lines.
- [x] Every type a selection rule routes to is a registered type (the check `AgentTypePromptTests` makes today on the
      delegator's prompt).
- [x] The following are removed, with no remaining reference:
  - `submit_task` in `WyrmService`, along with whatever of `get_tasks`, `get_task` and `get_markdown` only it fed;
  - `WyrmRunner`;
  - `WyrmAgent`;
  - `SelectAgentTool`;
  - `select_agent`'s entries in `TurnReceipt` and DragonService's status text;
  - the tests of those parts.
- [x] CLAUDE.md no longer describes the delegator, and names the guide.

## Out of scope

- Wyrm's pre-analysis agent (`WyrmPreAnalysisAgent`) and `WyrmProcessingService`. They stay; only the delegator goes.
- The `/wyvern` connection's other commands (the web client's command router, TASK-137).

## Human test plan

N/A — prompt content and removals, covered by automated tests.

## Implementation plan

1. **The guide.** Move `WyrmAgent.Descriptions` into a new `Services/AgentTypeGuide.cs`, and add:
   - `AgentTypeGuide.Text()`: one `- **type**: description` line per type, in `PromptGroups` order and under its
     group heading, followed by the selection rules (the six ordered rules and their examples from the delegator's
     prompt, with "Call select_agent" dropped);
   - `AgentTypeGuide.Text(exclude)` for the reassignment, which leaves the already-tried types out.
2. **Where it goes:**
   - Wyvern's analysis user message, built in `Wyvern.cs`. Find where `AnalyzeAsync` builds the prompt.
   - `Wyvern.ChooseAgentTypeAsync`, replacing the "Valid agent types: a, b, …" line.
   - Wyrm's pre-analysis user message, rule 3.
   - None of them in a system prompt.
3. **Remove:**
   - `WyrmAgent`, `WyrmRunner` and `SelectAgentTool`;
   - `AgentFactory`'s `"wyrm"` case and `WyrmFactory.CreateWyrm`. The `wyrm` agent settings key stays: it configures
     the pre-analysis;
   - `WyrmService`'s `submit_task`, `get_tasks`, `get_task`, `get_markdown`, its `TaskTracker` and
     `WebSocketRequest.Task` / `TaskId`, where nothing else reads them; `ping` and the command router stay;
   - `select_agent` in `TurnReceipt` and DragonService's status text.
4. **Tests:**
   - Delete `WyrmDelegatorToolsTests` and `SelectAgentCaptureTests`.
   - `ScriptedModelSeamTests`: drop the two-recommendations test, whose subject is gone.
   - `WyvernQuestionsTests`: drop the delegator line.
   - `KoboldToolNamesTests`: drop `select_agent` from the known names.
   - `LlmUsageTrackingTests`: track `CreateWyrmPreAnalysisAgent` instead.
   - `AgentTypePromptTests`: move the delegator's checks onto the guide (every registered type is described, every
     routed type exists), and check that each of the three choosers' prompts carries the guide.
5. **Docs:**
   - CLAUDE.md: the Wyrm note, the Dragon tools list (`select_agent`), and TASK-304's anti-pattern line.
   - The READMEs and docs that list `WyrmAgent`, `WyrmRunner` or `select_agent` as current files or tools.
6. **Mutations:**
   - a guide without one type's description;
   - a rule routing to an unknown type;
   - Wyvern's analysis without the guide;
   - `ChooseAgentTypeAsync` without it.

## Outcome

**The fix.** `AgentTypeGuide` (`Services/AgentTypeGuide.cs`) now holds the retired delegator's guidance:
- a line saying what each registered type is for, under its group;
- the six selection rules, in order.

`Text(exclude)` renders it. It goes in the user message of the three places that choose an agent type, none of
which had any guidance before:
- **Wyvern's analysis**, a new "CHOOSING agentType" section, which sets every task's type;
- **`ChooseAgentTypeAsync`**, with the tried types left out; this replaced a comma-separated list of names;
- **Wyrm's pre-analysis**, a "CHOOSING AGENT TYPES" section that rule 3 points to.

**What was removed:**
- the delegator itself: `WyrmAgent`, `WyrmRunner` and `SelectAgentTool`;
- `AgentFactory`'s `wyrm` case and `WyrmFactory.CreateWyrm`, with its dead helper `BuildKoboldLairConfig`;
- in `/wyvern`: `submit_task`, `get_tasks`, `get_task` and `get_markdown`, its `TaskTracker`,
  `WebSocketRequest.Task` / `TaskId`, and four constructor dependencies;
- `select_agent` in `TurnReceipt` and in DragonService's status text.

`ping` and the web client's command router remain. So does the `wyrm` settings key, which configures the
pre-analysis.

**Proof (step 6).** Each mutation was undone afterwards, and `cmp` confirmed the files were restored. Of the 14
tests in `AgentTypePromptTests` and `WyvernLookupAnswerTests`:

| Mutation | Failed | Tests that failed |
|---|---|---|
| A type with no description | 1/14 | `The_guide_describes_every_registered_type_and_routes_only_to_registered_ones` |
| A rule routing to an unknown type | 1/14 | the same test |
| Wyvern's analysis without the guide | 1/14 | `Wyverns_analysis_carries_the_guide` |
| `ChooseAgentTypeAsync` back on the bare list | 1/14 | `The_agent_type_question_carries_the_guide_without_the_tried_types` |
| Wyrm's pre-analysis without the guide | 1/14 | `Wyrms_user_message_carries_the_guide_and_restates_no_list` |
| `exclude` ignored | 2/14 | `The_guide_leaves_out_the_types_already_tried`, and the reassignment test |

Contract pins, which no mutation broke: TASK-304's list tests, and `WyvernLookupAnswerTests`' earlier tests.

**Judgement calls.**
- The guide goes in user messages, never in system prompts: CLAUDE.md caps a prompt at about 80 lines, and the
  analysis prompt already carries the list. A test checks that Wyvern's system prompt does not carry the rules.
- I removed `get_tasks`, `get_task` and `get_markdown` with `submit_task`. They only read the in-memory tracker that
  `submit_task` filled, so without it they would always answer empty.
- Rejected: keeping `submit_task` as a thin wrapper that calls the guide. It had no client, and a wrapper would keep
  a dead protocol alive.
- The docs listed `select_agent` as a Warden tool, which it never was. Those lines were removed, and CLAUDE.md's
  "Agent Types" count now matches the registry's 21 types.

**Flagged, not fixed.** FEATURE-011, "WyrmAgent agent-type selection voting", and FEATURE-040 D1 name the retired
`WyrmAgent`. The choice they mean is now made by Wyvern's analysis and `ChooseAgentTypeAsync`. That is for whoever
picks up FEATURE-011, which is still an idea, and it is not a defect, so no task was filed.

## Progress log

- step 2 — picked (the user: continue; next after TASK-313, building on it)
- step 3 — verified: held (no client sends submit_task; the three choosers get a bare list); CreateWyrm has no caller outside a test
- step 3b — planned: written here (many files, five criteria)
- step 4 — layer: local
- step 5 — guide in DraCode.KoboldLair/Services/AgentTypeGuide.cs, wired into WyvernAgent.cs, Wyvern.cs (ChooseAgentTypeAsync), WyrmPreAnalysisAgent.cs; removed WyrmAgent, WyrmRunner, SelectAgentTool, the /wyvern task commands, CreateWyrm; tests in AgentTypePromptTests and WyvernLookupAnswerTests; affected suites 48/48; full suite 1684/1684
- step 6 — six mutations: no description 1/14, unknown routed type 1/14, analysis without guide 1/14, reassignment bare list 1/14, pre-analysis without guide 1/14, exclude ignored 2/14; restored, cmp clean
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
