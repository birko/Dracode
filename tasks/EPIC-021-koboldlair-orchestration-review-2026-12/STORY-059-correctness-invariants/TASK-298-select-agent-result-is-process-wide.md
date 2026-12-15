---
id: TASK-298
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-29]
pr: null
github-issue: null
jira-key: null
---

# select_agent keeps its result in one process-wide field, so two selections at once can swap

## Context

`SelectAgentTool` (`Agents/Tools/SelectAgentTool.cs:108`) stores the chosen type in a static dictionary.
`WyrmRunner.GetRecommendationAsync` (`Orchestrators/WyrmRunner.cs:194`) calls `ClearSelection()`, runs the
delegator, then `GetLastSelection()`. The lock makes each access safe, not the sequence: two calls at once (two
tasks through `WyrmService`, `DraCode.KoboldLair.Server/Services/WyrmService.cs:198`) can read each other's result
or clear it. The planner had the same defect and got a per-run capture in TASK-195; `ReflectionTool` in TASK-120.

Which callers reach this path during a normal project run was not traced; `WyrmService` is the confirmed one.

## Acceptance criteria

- [ ] The selection is held per run (the capture pattern of `CreateImplementationPlanTool.Capture()`), with no
      static state
- [ ] Test: two selections run concurrently each get their own type
- [ ] The callers of `GetRecommendationAsync` are listed in the task's notes

## Out of scope

- The delegator's tool set (TASK-281)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-298` — leave empty until then._
