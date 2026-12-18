---
id: TASK-321
parent: STORY-059
feature: null
status: todo
priority: P3
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A slow run in one area still delays the next tasks of its project's other areas

## Context

Spawned from TASK-290. A cycle now starts each project's work and does not wait for it, so projects no longer wait on
each other; but a project whose work from an earlier cycle is still going is skipped. That work
(`DrakeExecutionService.ProcessProjectAsync`) awaits every Drake's runs, so a task that becomes ready in area B waits
for area A's slowest run of the same project to end.

The project is the unit on purpose: within it, a Drake's reload (`Drake.ReloadTasksFromFileAsync`) recovers as orphans
the Working tasks with no Kobold mapped, and has never run beside that Drake's own runs. Going per area means proving
that reload, orphan recovery and the completion check (`CheckProjectCompletionAsync`, which removes Drakes) are safe
beside a live run of the same Drake, or keeping each Drake's work whole while areas go on independently.

## Acceptance criteria

- [ ] A ready task in one area starts within a cycle while another area of the same project has a run going
- [ ] A Drake never reloads or recovers orphans beside its own run, or that is shown safe by a test
- [ ] The project's completion check never removes a Drake with a run going

## Out of scope

- Across projects (TASK-290)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-321` — leave empty until then._
