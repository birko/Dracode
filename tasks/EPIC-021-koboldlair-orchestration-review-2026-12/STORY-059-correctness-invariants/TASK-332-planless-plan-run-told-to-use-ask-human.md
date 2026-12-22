---
id: TASK-332
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [FIELD-060]
pr: null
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

Rare: only a project with external paths, and only when planning fails with an unexpected exception.

## Acceptance criteria

- [ ] A run without a plan is never told to use `ask_human` unless it holds it: either the note is chosen by what the
      run holds, or such a run gets `ask_human`
- [ ] `KoboldToolNamesTests` covers a plan run whose task has no plan, with the ask-human note

## Out of scope

- Other tool names in prompts (TASK-300 covered them)

## Human test plan

N/A — fully covered by automated tests.

## Progress log

- step 2 — picked; ranked above TASK-310 and TASK-333–335 because it is the pool's only defect (a prompt naming a tool the run is not offered, a wasted or failed tool call), the rest are refactors
