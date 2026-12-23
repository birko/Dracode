---
id: TASK-356
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-106]
pr: null
github-issue: null
jira-key: null
---

# Changing one decision-gate setting clears the two approval settings

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-106.** `DraCode.KoboldLair.Server/Api/DecisionGateEndpoints.cs:81`. Copy() omits PlanRevisionApproval and
  TaskRefinementApproval, and SetDecisionGateAsync replaces the whole stored policy. A project with
  planRevisionApproval=true that gets PATCH {"maxQuestionsPerTask":5} loses planRevisionApproval, though a setting
  left out should stay. The chat tool's own Copy includes both. The spec states the current behaviour.

## Acceptance criteria

- [ ] A PATCH leaves every setting it does not name as it was, the two approval settings included
- [ ] Tests: each setting survives a PATCH of another

## Out of scope

- SH-108, a non-number answered with a server error, is unverified: [[TASK-359]]

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-356` — leave empty until then._
