---
id: TASK-332
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [FIELD-060]
pr: 255
github-issue: null
jira-key: null
---

# A plan run whose task got no plan is told to confirm a location with ask_human, which it does not hold

## Context

Found by TASK-311's test `KoboldToolNamesTests.A_plan_run_whose_task_has_no_plan_names_only_tools_it_holds`, written
when TASK-311 removed the basic plan path.

Drake writes the external-location note into a task's specification context (`Drake.ExternalLocationNote`, TASK-300)
saying "use the ask_human tool to confirm the location" whenever planning is on and a planner exists
(`Drake.cs`, `_planningEnabled && _planService != null && _plannerAgent != null`). A task whose planning threw
anything but `PlanningFailedException` still runs (TASK-284), with no plan: `Kobold.StartWorkingWithPlanAsync` hands
it to `RunWithoutPlanAsync`, which offers none of the plan tools, `ask_human` included (`AddAskHumanTool` needs a
plan). So that run's prompt names a tool its model is not offered, the rule `KoboldToolNamesTests` pins. Before
TASK-311 the same held on the basic path with no plan.

**Rescoped on re-verification:** Drake itself sends such a task to `StartWorkingAsync` (its `StartKoboldWorkAsync`
branch when the Kobold holds no plan), not to the plan run; that is the path a real task takes, with the same gap.
A plan run Drake did not wire to ask (`OnAskHuman` unset) has it too.

Rare: only a project with external paths, and only when planning fails with an unexpected exception.

## Acceptance criteria

- [x] A run without a plan is never told to use `ask_human` unless it holds it: either the note is chosen by what the
      run holds, or such a run gets `ask_human`
- [x] `KoboldToolNamesTests` covers a plan run whose task has no plan, with the ask-human note

## Out of scope

- Other tool names in prompts (TASK-300 covered them)

## Human test plan

N/A — fully covered by automated tests.
## Outcome

A run that does not hold `ask_human` is no longer told to use it.

**The fix.** `Kobold.SpecificationForPrompt()` is now the one place that writes the specification context into a prompt. It is
used by the plan-less run, the prompt builder and the resume note. When the run does not hold `ask_human`, it swaps
the external-location note that names `ask_human` for the one that says not to create a new location.
- Whether a run holds `ask_human` is decided by `Kobold.HoldsAskHuman` (`OnAskHuman` set and a plan present). That is
  the same rule `AddAskHumanTool` uses to offer the tool.
- The note's text moved to `Kobold.ExternalLocationNote`, and `Drake.ExternalLocationNote` forwards to it, so the
  model layer does not reach into the orchestrator.

**Tests.** `KoboldToolNamesTests.A_run_without_ask_human_is_told_the_note_without_it_and_names_only_tools_it_holds`
has three cases:
- a plan-less run (Drake's path);
- a plan run whose task has no plan;
- a plan run not wired to ask.

It replaces two facts that had used the note without `ask_human` to avoid the bug.

**Proof that the tests can fail.** Two mutations, each reverted and checked with `cmp`:
- with the rewrite turned off, 3 of 15 failed (all three cases);
- with `HoldsAskHuman` always true, 3 of 15 failed (all three cases).

`A_plan_run_names_only_tools_it_holds_and_is_told_to_ask_with_ask_human` and `ExternalLocationNoteTests` are contract
pins on the side that does ask, and they passed throughout. Suite: 1751/1751.

**Judgement call.** The note is rewritten when the prompt is built, not chosen by Drake. Drake writes the
specification context before planning, so it cannot know whether the task will get a plan. The stricter option,
building the context again after planning, would have touched Drake's assignment path, which is shared with the
specification reload (TASK-297), for a rare case.

## Progress log

- step 2 — picked; ranked above TASK-310 and TASK-333–335 because it is the pool's only defect (a prompt naming a tool the run is not offered, a wasted or failed tool call), the rest are refactors
- step 3 — verified: rescoped: Drake sends a task with no plan to StartWorkingAsync (not the plan run), with the same gap; a plan run not wired to ask has it too
- step 3b — not planned: 2 criteria, one seam (the prompt's specification context), no feature:, no unknowns
- step 4 — layer: local
- step 5 — fix in Kobold.cs (SpecificationForPrompt, HoldsAskHuman, ExternalLocationNote moved), KoboldPromptBuilder.cs, Drake.cs; tests in KoboldToolNamesTests; CLAUDE.md; suite 1751/1751
- step 6 — rewrite off: 3/15 failed; HoldsAskHuman always true: 3/15 failed; fix-dependent = the 3 cases of A_run_without_ask_human_is_told_the_note_without_it_and_names_only_tools_it_holds; contract pins = A_plan_run_names_only_tools_it_holds_and_is_told_to_ask_with_ask_human, ExternalLocationNoteTests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
