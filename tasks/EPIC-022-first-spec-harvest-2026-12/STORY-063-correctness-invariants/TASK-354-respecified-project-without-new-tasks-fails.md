---
id: TASK-354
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
findings: [SH-66]
pr: null
github-issue: null
jira-key: null
---

# A changed specification that needs no new task sends the project to Failed

## Context

Found by the first spec harvest (code at 5e2e449). Confirmed by reading the code; not reproduced by running it.

- **SH-66.** `DraCode.KoboldLair/Orchestrators/Wyvern.cs:830`. An analysed project whose tasks are all planned gets a
  text-only specification edit (no Ready or Draft feature). The prompt lists the existing tasks with 'do NOT re-emit;
  create tasks only for New Features'. The obedient reply has no tasks, so the analysis throws 'contained no tasks'
  and ProjectService marks the project Failed.

## Acceptance criteria

- [ ] A re-analysis that finds nothing to add keeps the project's tasks and its working status
- [ ] A first analysis with no tasks still fails with its reason
- [ ] Tests: both

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-354` — leave empty until then._
