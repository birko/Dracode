---
id: TASK-320
parent: STORY-059
feature: null
status: todo
priority: P2
assignee: agent
created: 2026-12-18
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A run resumed from its saved conversation works from the specification as it was, never hearing it changed

## Context

Spawned from TASK-297. Every run path now checks the specification before its first model call and, on a change,
replaces its text in `Kobold.SpecificationContext`. A plan run that resumes from its conversation checkpoint
(`Kobold.RunPlanStepsAsync`, `LoadResumableCheckpointAsync`) does not send that context again: the model gets the
restored conversation, whose first message carries the specification as it was when the task first ran, and a resume
message that says nothing about the change. So a task stopped (a person's question, a restart, an escalation) while the
specification changed carries on against the old one.

## Acceptance criteria

- [ ] A resumed run whose specification changed since its checkpoint is told so before it continues, with the current
      specification text (or what changed), and with the constraints block intact
- [ ] A resumed run whose specification did not change is told nothing new
- [ ] Test with a saved checkpoint and a changed specification file

## Out of scope

- A specification that changes while a run is going (between two model calls)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-320` — leave empty until then._
