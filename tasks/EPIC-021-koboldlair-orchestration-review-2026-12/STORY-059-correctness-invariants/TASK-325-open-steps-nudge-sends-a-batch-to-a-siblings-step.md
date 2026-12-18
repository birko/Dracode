---
id: TASK-325
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# In parallel mode the open-steps nudge can send a batch to work on another batch's step

## Context

Found while fixing TASK-303 (2026-12-18), read in the code, **not measured**. Parallel step execution is off by default.

When a plan run's model ends its turn with steps open, it is told once which steps are open
(`Kobold.OpenStepsNudge`, TASK-288): "Step N (…) is still open … Call a tool to work on step N now". The nudge reads the
whole plan (`RunOutcomePolicy.FromPlan(plan)` and `plan.Steps`). A parallel batch's copy holds every step, its siblings'
included, and those read Pending in it (the copy was loaded before the siblings ran). So a batch that finished its own
steps is told to work on a sibling's step, and may redo work another Kobold is doing in the same worktree at the same time.

The batch's run verdict reads the whole plan the same way, so a batch that finished its own steps ends "unfinished"
(Working) rather than Done; Drake's parallel path does not read a batch's verdict except for a failure, so that part has
no effect today.

## Acceptance criteria

- [ ] A parallel batch's open-steps nudge names only its own assigned steps, and none when those are done
- [ ] A test with a batch copy whose own steps are done and a sibling's step open: no nudge
- [ ] Whether a batch's verdict should read only its own steps is decided and recorded (and changed if so)

## Out of scope

- Merging a batch's reflections and escalations, and completing the plan after the last group (TASK-303)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-325` — leave empty until then._
