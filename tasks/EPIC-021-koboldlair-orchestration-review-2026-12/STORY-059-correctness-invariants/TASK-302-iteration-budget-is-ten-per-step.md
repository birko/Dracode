---
id: TASK-302
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-33]
pr: null
github-issue: null
jira-key: null
---

# A plan run's iteration limit is ten per step whatever the configured maximum

## Context

`Kobold.cs:1271-1272` (and 1036-1041) computes `perStepBudget = min(maxIterations / totalSteps + 2,
MaxIterationsPerStep)` and runs for `perStepBudget × totalSteps`. `MaxIterationsPerStep` defaults to 10 and no
KoboldLair setting changes it. A two-step plan therefore gets 20 iterations and a one-step plan 10, counting the
`reflect` and `update_plan_step` calls, whatever `maxIterations` says. Short plans for hard steps run out; the
task is then an incomplete run.

## Acceptance criteria

- [ ] The limit is documented and settable (`KoboldLair:Planning` or the agent's options), and the configured
      maximum is honoured for short plans
- [ ] `reflect` and `update_plan_step` turns do not use up a step's working budget, or the budget allows for them
- [ ] A test pins the budget for plans of 1, 2 and 10 steps

## Out of scope

- What happens when the limit is reached (TASK-288)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-302` — leave empty until then._
