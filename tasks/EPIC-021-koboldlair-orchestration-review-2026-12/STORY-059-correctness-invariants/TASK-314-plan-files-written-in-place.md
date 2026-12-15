---
id: TASK-314
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-18]
pr: null
github-issue: null
jira-key: null
---

# Plan files, the plan index, checkpoints and planning-context.json are written in place

## Context

Spawned from TASK-291's out-of-scope line ("the plan files and `planning-context.json`, unless they share the same write
helper": they do not). TASK-291 made task files atomic (Birko's `AtomicFile`). These files are still written with
`File.WriteAllTextAsync`, which truncates in place, so a kill mid-write can leave them cut off:

- `KoboldPlanService.cs` about lines 251 (`plan-index.json`), 389 (`{plan}-plan.json`), 394 (`{plan}-plan.md`) and 749
  (the conversation checkpoint `{plan}-context.json`, TASK-133);
- `SharedPlanningContextService.cs` about line 846 (`planning-context.json`).

Plans also live in the database (`SqlPlanRepository`, TASK-267), so check which copy a load prefers before judging the
damage: a cut-off checkpoint loses a resumed run's conversation; a cut-off index may lose plan lookups. Also check what
each load does with a file that does not parse (TASK-291 made the task file's an error, never empty).

## Acceptance criteria

- [ ] Each file above is written through a temp file swapped in
- [ ] What each load does with a cut-off file is stated, and none reads it as "nothing there" where that loses work
- [ ] A test per writer: an interrupted write leaves the previous file whole

## Out of scope

- Task files (TASK-291, done)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-314` — leave empty until then._
