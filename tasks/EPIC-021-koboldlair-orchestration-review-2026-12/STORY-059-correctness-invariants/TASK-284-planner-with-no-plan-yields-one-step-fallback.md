---
id: TASK-284
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-6]
pr: null
github-issue: null
jira-key: null
---

# A planner that returns no plan, even on a failed model call, yields a one-step "Execute task" plan

## Context

`KoboldPlannerAgent.CreatePlanAsync` (`Agents/KoboldPlannerAgent.cs:174-200`) runs the planner and reads the plan
its tool captured. When there is none (the model never called `create_implementation_plan`, or the model call
failed) it builds a plan of one step, "Execute task", with no files, sets it Ready and returns it as if planned.
That plan has nothing for step validation to check, gets the smallest iteration budget (TASK-302), and hides a
provider failure behind a run that then starts anyway.

## Acceptance criteria

- [ ] A failed planner model call surfaces as a failure with its classification (`LlmFailure`), not as a plan
- [ ] A planner that answered without a plan is asked once more; still none fails the planning with a reason the
      task shows
- [ ] No code path returns the one-step fallback plan silently; a regression test covers both cases

## Out of scope

- `RevisePlanAsync` returning null, which already goes to a person on the escalation card (TASK-269)
- Giving the planner read tools (TASK-308)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-284` — leave empty until then._
