---
id: TASK-303
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-34, CR-35]
pr: null
github-issue: null
jira-key: null
---

# In parallel mode a batch's reflections and escalations are not saved, and a plan may never complete

## Context

Parallel step execution is off by default.

- **CR-34, confirmed.** `KoboldPlanService.SaveBatchCopyAsync` (about 326-349) merges a batch's steps, log and
  status into the stored plan, not its `Reflections` or `Escalations`: a batch's escalation is never on the plan.
- **CR-35, plausible.** The run hooks and `update_plan_step` advance on the plan-wide `CurrentStepIndex`
  (`Kobold.cs:1431`, `UpdatePlanStepTool.cs` about 236), so a batch never stops through the hook, and only a copy
  that sees every step marks the plan Completed: a last group of two batches may never reach Done. Batches also
  share one worktree, with `edit_file` not atomic and commands running side by side. Reproduce first.

## Acceptance criteria

- [ ] A batch's reflections and escalations are merged into the stored plan
- [ ] CR-35 is reproduced or shown not to happen; if real, a plan whose last group has several batches completes
- [ ] Tests for both

## Out of scope

- Turning parallel mode on by default

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-303` — leave empty until then._
