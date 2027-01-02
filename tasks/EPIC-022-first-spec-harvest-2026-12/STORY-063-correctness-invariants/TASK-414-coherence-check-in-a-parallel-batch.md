---
id: TASK-414
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2027-01-02
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A coherence revision in a parallel batch is not saved

## Context

Found while fixing TASK-402, by reading the code; not reproduced by running it.

- **What happens:** with `Planning:CoherenceCheck` on and `Planning:ExecutionMode` parallel, a batch that finishes a step asks which later steps no longer hold and rewrites them in its own copy of the plan. A batch's copy saves only its own steps, so a rewritten step of another batch or of a later group is dropped, and runs as it was planned. The Kobold is told the step was revised.
- **Where:** `DraCode.KoboldLair/Agents/Tools/UpdatePlanStepTool.cs`, `CheckCoherenceAsync`; `DraCode.KoboldLair/Services/KoboldPlanService.cs`, `SaveBatchCopyAsync`.
- **Needs:** both settings, each off by default.
- **Fix:** save the revision of a step that has not started (a later group's) into the stored plan, with `CoherenceRevisedSteps`; leave a step a sibling is working on alone. A group loads the stored plan before it starts, so it then hears the revision.

## Acceptance criteria

- [ ] A later group runs a step as the check revised it
- [ ] A step a sibling batch works on is never rewritten under it
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- The check in a run of the whole plan (TASK-028)

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-414` — leave empty until then._
