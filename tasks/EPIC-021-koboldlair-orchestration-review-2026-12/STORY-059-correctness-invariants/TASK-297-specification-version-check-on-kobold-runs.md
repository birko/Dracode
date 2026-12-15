---
id: TASK-297
parent: STORY-059
feature: null
status: todo
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-28]
pr: null
github-issue: null
jira-key: null
---

# A Kobold's specification check drops the constraints on one path and never runs on the others

## Context

CLAUDE.md says Kobolds capture the specification version when assigned and detect a change before execution.

- `_assignedSpecificationHash` is never set, so on the no-plan path `EnsureCurrentSpecificationAsync`
  (`Kobold.cs:617-628`) always decides the specification changed and replaces the context with the raw file. That
  drops the "⛔ PROJECT CONSTRAINTS" block Drake put in front of it (`Drake.cs:637`).
- The plan paths (`StartWorkingWithPlanAsync`, `RunPlanStepsAsync`) never call the check, so a specification
  changed while a task waits is not noticed there.

## Acceptance criteria

- [ ] The hash and version are recorded when the Kobold is given its specification
- [ ] A reload keeps the constraints block (and anything else Drake added around the specification)
- [ ] Every run path checks the version before its first model call
- [ ] Tests: unchanged specification is not reloaded; a changed one is, with constraints intact, on each path

## Out of scope

- What a running task does when the specification changes under it mid-run

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-297` — leave empty until then._
